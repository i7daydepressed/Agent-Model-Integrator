"""Интеграция доверенного канала панели AMI с локальными имитаторами."""

import argparse
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import select
import shutil
import subprocess
import tempfile
import threading
import time
import uuid

import check_catalog
import check_connections
import check_limits
import check_sber
from check_service import ALIAS, MODEL, request, require


PROVIDER_FIELDS = {"id", "name", "status", "refreshedAt", "deferred", "keyRejected", "models", "total",
                   "view", "pages", "matches", "unknownCount", "unavailableCount", "batchToken"}
MODEL_FIELDS = {"id", "name", "available", "verified", "answeredAt", "error", "retryAt", "search", "token",
                "suspended", "unavailableReason", "probeEffort", "probe", "settings", "sharedName"}


def utc(value):
    if value is None:
        return None
    require(isinstance(value, str), "Формат времени")
    stamp = datetime.fromisoformat(value.replace("Z", "+00:00"))
    require(stamp.tzinfo is not None and stamp.utcoffset().total_seconds() == 0, "Время должно быть в UTC")
    return stamp.timestamp()


def counts(*receivers):
    return tuple(receiver.connections for receiver in receivers)


class Control:
    """Читает расширенный ответ, сохраняя прежний контракт управляющего канала."""

    def __init__(self, service, *receivers):
        self.service = service
        self.receivers = receivers

    def command(self, name="dashboard", outcome="ok", *, network=False, tagged=True, request_id=None):
        service = self.service
        before = counts(*self.receivers)
        request_id = (request_id or uuid.uuid4().hex) if tagged else None
        command = request_id + ":" + name if tagged else name
        service.child.stdin.write((command + "\n").encode())
        line = bytearray()
        until = time.monotonic() + 15
        while not line.endswith(b"\n"):
            left = until - time.monotonic()
            require(left > 0 and select.select([service.child.stdout], [], [], left)[0], "Нет ответа панели")
            part = os.read(service.child.stdout.fileno(), 4096)
            require(part and len(line) + len(part) <= 128 * 1024, "Размер ответа панели")
            line.extend(part)
        require(line.count(b"\n") == 1, "Не одна строка ответа панели")
        reply = json.loads(line)
        dashboard = reply.pop("dashboard", None)
        require("requestId" in reply and reply.pop("requestId") == request_id, "Нет идентификатора управляющего запроса")
        if hasattr(service, "ready"):
            expected = service.ready
        else:
            expected = dict(service.initial, configured=bool(service.enabled))
        require(reply == expected, "Изменён экземпляр или статус дочерней службы")
        require(not network or name == "reload" or name.startswith("probe-"), "Неизвестное сетевое действие")
        if not network:
            require(before == counts(*self.receivers), "Чтение или галочка вызвали сеть")
        self.validate(dashboard, outcome)
        return dashboard

    def validate(self, data, outcome):
        require(isinstance(data, dict) and set(data) == {"outcome", "providers", "searchLinked"}
                and data["outcome"] == outcome, "Результат действия панели")
        require(type(data["searchLinked"]) is bool, "Связь клиента поиска")
        check_catalog.safe(data, self.service)
        text = json.dumps(data, ensure_ascii=False)
        require(not any(value in text for value in ("fixture-service", "fixture-rotated", "fixture-private",
                                                    "AMI_FIXTURE_EXA_INTERNAL_DETAIL")), "Служебные данные панели")
        require(isinstance(data["providers"], list), "Список подключений панели")
        ids = set()
        tokens = set()
        for provider in data["providers"]:
            require(set(provider) == PROVIDER_FIELDS and provider["id"] not in ids
                    and isinstance(provider["name"], str) and provider["name"] and
                    re.fullmatch(r"[a-z_]+", provider["status"]) is not None
                    and type(provider["deferred"]) is bool and isinstance(provider["models"], list)
                    and type(provider["keyRejected"]) is bool
                    and type(provider["total"]) is int and provider["total"] >= len(provider["models"])
                    and 0 <= provider["matches"] <= provider["total"]
                    and provider["pages"] == max(1, (provider["matches"] + 4) // 5)
                    and provider["view"]["providerId"] == provider["id"]
                    and 0 <= provider["view"]["page"] < provider["pages"]
                    and len(provider["models"]) == min(5, provider["matches"] - provider["view"]["page"] * 5),
                    "Поля подключения панели")
            ids.add(provider["id"])
            utc(provider["refreshedAt"])
            models = set()
            for model in provider["models"]:
                require(set(model) == MODEL_FIELDS and isinstance(model["id"], str) and model["id"] not in models
                        and isinstance(model["name"], str) and model["name"]
                        and all(type(model[key]) is bool for key in ("available", "verified", "search", "suspended"))
                        and (model["available"] or not model["verified"])
                        and (not model["suspended"] or model["search"])
                        and (model["unavailableReason"] is None) == model["available"], "Поля модели панели")
                require((model["probeEffort"] in ("none", "minimal", "low", "medium", "high", "xhigh"))
                        if model["available"] else model["probeEffort"] is None, "Усилие проверки доступа")
                models.add(model["id"])
                utc(model["answeredAt"])
                utc(model["retryAt"])
                error = model["error"]
                require(error is None or isinstance(error, str) and re.fullmatch(r"[a-z0-9_]+", error),
                        "Код ошибки модели")
                token = model["token"]
                require(token is None and not model["available"] or
                        isinstance(token, str) and re.fullmatch(r"[0-9a-fA-F]{32}", token) and token not in tokens,
                        "Токен действия панели")
                if token is not None:
                    tokens.add(token)

    def view(self, page=0, provider="cloudru", **filters):
        view = dict(providerId=provider, page=page, **filters)
        return self.command("view-" + json.dumps(view))

    def toggle(self, model, allow, outcome="ok"):
        require(isinstance(model["token"], str), "Нет токена действия")
        return self.command(("exa-on-" if allow else "exa-off-") + model["token"], outcome)


def entry(data, provider_id):
    matches = [row for row in data["providers"] if row["id"] == provider_id]
    require(len(matches) == 1, "Подключение панели отсутствует")
    return matches[0]


def card(data, provider_id, model_id):
    matches = [row for row in entry(data, provider_id)["models"] if row["id"] == model_id]
    require(len(matches) == 1, "Модель панели отсутствует")
    return matches[0]


def cards(data, provider_id):
    return {row["id"]: row for row in entry(data, provider_id)["models"]}


def page_content(data):
    # токен относится к показанной странице и обновляется при перелистывании
    providers = [dict(provider, batchToken=None, models=[{key: value for key, value in row.items() if key != "token"}
                                       for row in provider["models"]]) for provider in data["providers"]]
    return dict(data, providers=providers)


def same_model(before, after, provider_id, model_id):
    require(card(before, provider_id, model_id) == card(after, provider_id, model_id),
            "Посторонняя модель изменилась")


def accepted(model, old=None):
    require(model["available"] and model["verified"] and model["error"] is None and
            model["retryAt"] is None and utc(model["answeredAt"]) is not None, "Нет подтверждения ответа")
    if old is not None and old["answeredAt"] is not None:
        require(utc(model["answeredAt"]) >= utc(old["answeredAt"]), "Время ответа стало меньше")


def healthy(data, mock):
    provider = entry(data, mock.provider)
    require(provider["status"] == "ready" and provider["name"] == check_catalog.LABELS[mock.provider]
            and utc(provider["refreshedAt"]) is not None and not provider["deferred"], "Каталог панели не готов")
    actual = cards(data, mock.provider)
    require(set(actual) == {row["id"] for row in mock.models}, "Состав моделей панели")
    for row in mock.models:
        actual_row = actual[row["id"]]
        require(actual_row["name"] == row["display_name"] and actual_row["available"] is row["available"],
                "Исходные название и доступность модели")


def rate_error(service, control, mock, before, retry):
    mock.mode = 429
    mock.inject = True
    mock.retry_values = () if retry is None else (str(retry),)
    previous = len(mock.calls), mock.other.connections
    start = time.time()
    body = check_catalog.payload(mock, mock.slugs[mock.primary], stream=True)
    with request(service.port, service.route + "/responses", 429, body) as response:
        check_limits.error_response(service, response, 429, "provider_limit", [] if retry is None else [str(retry)])
    require((len(mock.calls), mock.other.connections) == (previous[0]+1, previous[1]), "Повтор или подмена при 429")
    after = control.command()
    old = card(before, mock.provider, mock.primary)
    model = card(after, mock.provider, mock.primary)
    require(model["available"] and not model["verified"] and model["error"] == "provider_limit"
            and model["answeredAt"] == old["answeredAt"], "Ошибка 429 на панели")
    stamp = utc(model["retryAt"])
    if retry is None:
        require(stamp is None, "Выдуман срок повторной попытки")
    else:
        require(stamp is not None and start + retry - 1 <= stamp <= time.time() + retry + 1,
                "Неверное время повтора на панели")
    same_model(before, after, mock.other.provider, mock.other.primary)
    mock.inject = False
    mock.mode = "ready"
    return after


def regular(dll, root):
    with check_limits.providers() as (cloud, sber), check_catalog.catalog_service(
            dll, root / "catalog", cloud, sber) as service:
        control = Control(service, cloud, sber)
        aliases = check_catalog.catalog(service, cloud, sber)
        for mock in (cloud, sber):
            check_catalog.bind(mock, aliases)
        initial = control.command(tagged=False)
        require(len(initial["providers"]) == 2 and not initial["searchLinked"] and control.command() == initial,
                "Чтение поменяло панель")
        for mock in (cloud, sber):
            healthy(initial, mock)
            require(all(not row["verified"] and row["answeredAt"] is None and row["error"] is None and
                        row["retryAt"] is None and not row["search"] for row in cards(initial, mock.provider).values()),
                    "Начальные признаки ответа или разрешения")
        check_catalog.check_call(service, cloud)
        first = control.command()
        accepted(card(first, cloud.provider, cloud.primary))
        same_model(initial, first, sber.provider, sber.primary)
        check_catalog.check_call(service, sber)
        current = control.command()
        accepted(card(current, sber.provider, sber.primary))
        same_model(first, current, cloud.provider, cloud.primary)
        for mock in (cloud, sber):
            failed = rate_error(service, control, mock, current, 15)
            unknown = rate_error(service, control, mock, failed, None)
            check_catalog.check_call(service, mock)
            current = control.command()
            accepted(card(current, mock.provider, mock.primary), card(unknown, mock.provider, mock.primary))

        check_catalog.check_call(service, sber, check_catalog.HIGH, "high")
        before = control.command()
        accepted(card(before, "sber", check_catalog.HIGH))
        sber.mode = 401
        check_catalog.post(service, check_catalog.payload(sber, sber.slugs[sber.primary]), 401)
        auth = control.command()
        require(entry(auth, "sber")["keyRejected"] and not entry(auth, "cloudru")["keyRejected"],
                "Отказ ключа должен относиться только к выбранному провайдеру")
        for identity in (sber.primary, check_catalog.HIGH):
            row = card(auth, "sber", identity)
            require(not row["verified"] and row["error"] == "provider_auth" and
                    row["answeredAt"] == card(before, "sber", identity)["answeredAt"],
                    "401 не сбросил подтверждение всего ключа")
        same_model(before, auth, "cloudru", cloud.primary)
        sber.mode = "ready"
        check_catalog.check_call(service, sber)
        current = control.command()
        accepted(card(current, "sber", sber.primary))
        require(not entry(current, "sber")["keyRejected"], "Успешный ответ не снял отказ ключа")
        print("PASS  панель запуска, независимые ответы, 429 с известным и неизвестным сроком")

        cached = card(current, cloud.provider, cloud.primary)
        reads = cloud.reads, sber.reads
        updated = control.command("reload", network=True)
        require((cloud.reads, sber.reads) == (reads[0]+2, reads[1]+2), "Количество GET при обновлении")
        for mock in (cloud, sber):
            healthy(updated, mock)
            require(utc(entry(updated, mock.provider)["refreshedAt"]) >= utc(entry(current, mock.provider)["refreshedAt"]),
                    "Обновление времени каталога")
        require(card(updated, cloud.provider, cloud.primary)["token"] != cached["token"], "Токен пережил reload")
        stale = control.toggle(cached, True, "stale")
        require(not card(stale, cloud.provider, cloud.primary)["search"], "Устаревшая команда включила разрешение")
        allowed = control.toggle(card(stale, cloud.provider, cloud.primary), True)
        require(card(allowed, cloud.provider, cloud.primary)["search"]
                and not card(allowed, sber.provider, sber.primary)["search"], "Разрешение перенесено между провайдерами")
        allowed = control.toggle(card(allowed, sber.provider, sber.primary), True)

        sber.page_error = 503
        broken = control.command("reload", network=True)
        require(entry(broken, cloud.provider)["status"] == "ready"
                and entry(broken, sber.provider)["status"] == "stale", "Частичный отказ обновления")
        denied = card(broken, sber.provider, sber.primary)
        require(not denied["available"] and not denied["verified"] and denied["search"] and denied["suspended"]
                and denied["token"] is not None,
                "Ранее сохранённое разрешение недоступной модели")
        invalid = control.toggle(denied, True, "failed")
        suspended = card(invalid, sber.provider, sber.primary)
        require(suspended["search"] and suspended["suspended"] and not suspended["available"],
                "Недоступная модель получила право")
        control.toggle(denied, False, "stale")
        revoked = control.toggle(suspended, False)
        require(not card(revoked, sber.provider, sber.primary)["search"]
                and card(revoked, cloud.provider, cloud.primary)["search"], "Отзыв недоступной модели")
        sber.page_error = None
        recovered = control.command("reload", network=True)
        healthy(recovered, sber)
        old = card(recovered, sber.provider, sber.primary)
        restored = control.toggle(old, True)
        previous = card(restored, sber.provider, sber.primary)
        service.command("rotate-sber")
        sber.key += "-rotated"
        replaced = control.command()
        require(not entry(replaced, sber.provider)["keyRejected"], "Отказ унаследован новым ключом")
        require(entry(replaced, sber.provider)["status"] == "not_loaded" and not cards(replaced, sber.provider)
                and card(replaced, cloud.provider, cloud.primary)["search"], "Смена ключа одного подключения")
        control.toggle(previous, False, "stale")
        fresh = control.command("reload", network=True)
        healthy(fresh, sber)
        row = card(fresh, sber.provider, sber.primary)
        require(not row["search"] and not row["verified"] and row["answeredAt"] is None and row["error"] is None
                and row["retryAt"] is None and row["token"] != previous["token"], "Старое состояние пережило смену ключа")
        check_catalog.check_call(service, sber)
        accepted(card(control.command(), sber.provider, sber.primary))
        service.command("remove-sber")
        absent = control.command()
        require(entry(absent, sber.provider)["status"] == "no_key" and not cards(absent, sber.provider)
                and card(absent, cloud.provider, cloud.primary)["search"], "Удаление ключа одного подключения")
        print("PASS  обновление, устаревший токен, отказ каталога, отзыв и смена ключа")


class CompletedPageProvider(check_catalog.Provider):
    def send(self, code, data):
        super().send(code, data)
        if code == 200 and self.path == "/v1/models?after=page-two":
            self.server.page_sent.set()


def cancel_reload(dll, root):
    with check_catalog.providers() as (cloud, sber):
        cloud.page_sent = threading.Event()
        cloud.RequestHandlerClass = CompletedPageProvider
        with check_catalog.catalog_service(dll, root / "cancel-reload", cloud, sber) as service:
            control = Control(service, cloud, sber)
            initial = control.command()
            require(cloud.page_sent.wait(2), "Первая загрузка каталога Cloud.ru не завершилась")
            cloud.page_sent.clear()
            sber.mode = "hold-page"
            sber.release.clear()
            sber.waiting.clear()
            identifier = uuid.uuid4().hex
            with ThreadPoolExecutor(max_workers=1) as pool:
                loading = pool.submit(control.command, "reload", "cancelled", network=True, request_id=identifier)
                try:
                    require(sber.waiting.wait(3), "Не началось обновление второй страницы")
                    # Cloud.ru завершает отправку, отменяем гарантированно удерживаемую страницу Sber
                    require(cloud.page_sent.wait(3), "Обновление Cloud.ru не завершилось")
                    service.child.stdin.write(("cancel-" + identifier + "\n").encode())
                    cancelled = loading.result(timeout=5)
                    require(sber.cancelled.wait(2), "Отмена reload оставила соединение с поставщиком")
                    require(entry(cancelled, "sber")["status"] == "ready" and
                            set(cards(cancelled, "sber")) == set(cards(initial, "sber")), "Отмена изменила прежний каталог")
                finally:
                    sber.release.set()
            sber.mode = "ready"
            control.command()
            healthy(control.command("reload", network=True), sber)
            print("PASS  адресная отмена reload и восстановление канала")


def paged(dll, root):
    with check_catalog.providers() as (cloud, sber):
        cloud.models.extend(dict(id=f"Fixture/Page{index:02d}", display_name=f"Page {index}",
                                 efforts=["none"], context_window=8192, supports_tools=False, available=True)
                            for index in range(111))
        with check_catalog.catalog_service(dll, root / "pages", cloud, sber) as service:
            control = Control(service, cloud, sber)
            aliases = check_catalog.catalog(service, cloud, sber)
            for mock in (cloud, sber):
                check_catalog.bind(mock, aliases)
            first = control.view()
            second = control.view(1)
            pages = [first, second] + [control.view(i) for i in range(2, 23)]
            require(all(entry(page, "cloudru")["pages"] == 23 and len(cards(page, "cloudru")) == 5 and
                        entry(page, "sber") == entry(first, "sber") for page in pages), "Страницы двух провайдеров")
            combined = [name for page in pages for name in cards(page, "cloudru")]
            require(len(combined) == 115 and set(combined) == {row["id"] for row in cloud.models},
                    "Пропущена или повторена карточка на страницах")
            require(control.command() == pages[-1] and page_content(control.view(999)) == page_content(pages[-1]),
                    "Текущая и предельная страницы")
            control.command("view-invalid", "failed")
            require(list(cards(control.view(query="page 110"), "cloudru")) == ["Fixture/Page110"], "Поиск по названию")
            require(list(cards(control.view(query="FIXTURE/PAGE110"), "cloudru")) == ["Fixture/Page110"], "Поиск по ID")
            require(entry(control.view(unavailable=False), "cloudru")["matches"] == 114, "Свернутая группа")
            found = control.view(query="disabled", unavailable=False)
            require(list(cards(found, "cloudru")) == [check_catalog.OFFLINE], "Поиск внутри свернутой группы")
            require(entry(control.view(filter="available"), "cloudru")["matches"] == 114, "Фильтр доступности")
            require(not cards(control.view(query="нет совпадений"), "cloudru"), "Пустой результат поиска")
            returned = control.view()
            require(page_content(returned) == page_content(first), "Возврат на первую страницу")
            control.toggle(card(first, "cloudru", cloud.primary), True, "stale")
            require(not card(control.command(), "cloudru", cloud.primary)["search"], "Токен прежней страницы принят")

            distant = next(iter(cards(second, "cloudru")))
            check_catalog.check_call(service, cloud)
            check_catalog.check_call(service, cloud, distant)
            before_first = control.view(0)
            before_second = control.view(1)
            accepted(card(before_first, "cloudru", cloud.primary))
            accepted(card(before_second, "cloudru", distant))
            control.view(0)
            cloud.mode = 401
            count, other = len(cloud.calls), sber.connections
            failure = check_catalog.post(service, check_catalog.payload(cloud, cloud.slugs[cloud.primary]), 401)
            require(failure["error"]["code"] == "provider_auth" and len(cloud.calls) == count + 1 and
                    sber.connections == other, "401 ушла на другой маршрут или повторилась")
            failed_first = control.command()
            failed_second = control.view(1)
            for page, model_id, previous in ((failed_first, cloud.primary, before_first),
                                             (failed_second, distant, before_second)):
                row = card(page, "cloudru", model_id)
                require(entry(page, "cloudru")["keyRejected"] and not entry(page, "sber")["keyRejected"] and
                        not row["verified"] and row["error"] == "provider_auth" and
                        row["answeredAt"] == card(previous, "cloudru", model_id)["answeredAt"],
                        "Отказ ключа потерян при перелистывании")
            cloud.mode = "ready"
            check_catalog.check_call(service, cloud, distant)
            recovered_second = control.command()
            accepted(card(recovered_second, "cloudru", distant), card(before_second, "cloudru", distant))
            recovered_first = control.view(0)
            rejected = card(recovered_first, "cloudru", cloud.primary)
            require(all(not entry(page, "cloudru")["keyRejected"] and not entry(page, "sber")["keyRejected"]
                        for page in (recovered_first, recovered_second)) and not rejected["verified"] and
                    rejected["error"] == "provider_auth" and
                    rejected["answeredAt"] == card(before_first, "cloudru", cloud.primary)["answeredAt"],
                    "Ответ другой модели не снял отказ ключа или подтвердил прежнюю модель")
        print("PASS  115 моделей, 23 страницы по пять, фильтры, поиск по ID и имени, непересекающиеся карточки и чтение без сети")
        print("PASS  отказ ключа на обеих страницах, успешный ответ другой модели снял отказ ключа")


def studio(dll, root):
    with check_sber.providers() as (cloud, sber), check_catalog.catalog_service(
            dll, root / "studio", cloud, sber, only="studio") as service:
        control = Control(service, cloud, sber)
        aliases, _ = check_sber.catalog(service, cloud, sber)
        data = control.command()
        require(set(cards(data, "cloudru")) == {MODEL} and set(cards(data, "sber")) == set(sber.models),
                "Модели настоящего формата каталога")
        for model in check_sber.SBER_MODELS:
            row = card(data, "sber", model)
            require(row["available"] and not row["verified"] and not row["search"], "Начальное состояние модели Sber")
        row = card(data, "sber", check_sber.UNKNOWN)
        require(not row["available"] and not row["verified"] and not row["search"] and
                row["unavailableReason"] == "capabilities_unknown" and row["settings"]["needsMode"],
                "Неподтверждённая модель получила разрешение")
        omni = card(data, "sber", check_sber.OMNI)
        require(omni["available"] and not omni["settings"]["canUseTools"], "Текстовая модель недоступна")
        for mock, model in ((cloud, MODEL), (sber, check_sber.SBER708), (sber, check_sber.SBER37)):
            check_sber.call(service, mock, model, aliases[model])
            accepted(card(control.command(), mock.provider, model))

        # реальная модель Sber занимает единственное место поставщика; reload не прерывает ее
        sber.mode = "hold"
        sber.release.clear()
        sber.waiting.clear()
        sber.cancelled.clear()
        model = check_sber.SBER37
        with check_catalog.pending(service, check_sber.payload(sber, aliases[model])) as conn:
            try:
                require(sber.waiting.wait(2), "Запрос не занял место Sber")
                with conn.getresponse() as response:
                    require(response.status == 200, "Открытие потока Sber")
                    for line in response:
                        if line.startswith(b"data: ") and json.loads(line[6:]).get("type") == "response.output_text.delta":
                            break
                    else:
                        raise AssertionError("Нет первой дельты Sber")
                    reads = cloud.reads, sber.reads
                    waiting = control.command("reload", network=True)
                    require((cloud.reads, sber.reads) == (reads[0]+1, reads[1])
                            and entry(waiting, "sber")["status"] == "ready" and entry(waiting, "sber")["deferred"]
                            and not entry(waiting, "cloudru")["deferred"],
                            "Обновление занятого Sber не отложено")
                    response.close()
                    conn.close()
                    require(sber.cancelled.wait(2), "Не закрыт запрос Sber")
            finally:
                sber.release.set()
        sber.mode = "text"
        check_sber.call(service, sber, model, aliases[model])
        reads = cloud.reads, sber.reads
        refreshed = control.command("reload", network=True)
        require((cloud.reads, sber.reads) == (reads[0]+1, reads[1]+1) and
                entry(refreshed, "sber")["status"] == "ready" and not entry(refreshed, "sber")["deferred"],
                "Отложенный каталог не обновился")
        folded = control.view(provider="sber", unknown=False)
        require(set(cards(folded, "sber")) == {*check_sber.SBER_MODELS, check_sber.OMNI}, "Свернутая группа Sber")
        found = control.view(provider="sber", unknown=False, query="Omni")
        require(set(cards(found, "sber")) == {check_sber.OMNI}, "Поиск в свернутой группе Sber")
        data = control.view(provider="sber")
        for mock, model in ((cloud, MODEL), (sber, check_sber.SBER708)):
            mock.mode = "probe"
            token = card(data, mock.provider, model)["token"]
            data = control.command("probe-" + token, network=True)
        require(card(data, "cloudru", MODEL)["probe"]["answer"] == "43" and
                card(data, "sber", check_sber.SBER708)["probe"]["answer"] == "47", "Смешались две 708B")
        print("PASS  Cloud.ru, Sber 708B/37B и неизвестные модели, занятой и восстановленный каталог")


def connection_permissions(dll, root):
    model_id = check_connections.MODELS[check_connections.SECOND]
    with check_connections.receiver(check_connections.Model) as model, check_connections.receiver(
            check_connections.Search) as search:
        state = root / "connections"
        with check_connections.service(dll, state, model, search) as bench:
            control = Control(bench, model, search)
            initial = control.command()
            require(initial["searchLinked"] and set(cards(initial, "cloudru")) == {MODEL, model_id}
                    and not any(row["search"] or row["verified"] for row in cards(initial, "cloudru").values()),
                    "Начальные разрешения поиска")
            bench.deny(bench.issue())
            bench.deny(bench.issue(alias=check_connections.SECOND))
            current = control.command()
            accepted(card(current, "cloudru", MODEL))
            accepted(card(current, "cloudru", model_id))

            old = card(current, "cloudru", MODEL)
            allowed = control.toggle(old, True)
            require(card(allowed, "cloudru", MODEL)["search"]
                    and not card(allowed, "cloudru", model_id)["search"], "Разрешение не относится к своей модели")
            stale = control.toggle(old, False, "stale")
            require(card(stale, "cloudru", MODEL)["search"], "Старая команда отозвала право")
            for _ in range(2):
                bench.accept(bench.issue())
            bench.deny(bench.issue(alias=check_connections.SECOND))

            enabled = control.toggle(card(control.command(), "cloudru", model_id), True)
            require(card(enabled, "cloudru", model_id)["search"], "Вторая модель не получила разрешение")
            bench.accept(bench.issue(alias=check_connections.SECOND))
            check_connections.check_cancel(bench)
            require(card(control.command(), "cloudru", MODEL)["search"], "Отмена вызова сняла галочку")

            # отзыв относится к текущему разрешению, даже если запрос поиска уже открыл соединение
            packet = bench.issue()
            search.waiting.clear()
            search.release.clear()
            before = search.calls
            with ThreadPoolExecutor(max_workers=1) as pool:
                active = pool.submit(bench.invoke, packet)
                try:
                    require(search.waiting.wait(3), "Нет активного подключения к поиску")
                    turned_off = control.toggle(card(control.command(), "cloudru", MODEL), False)
                    require(not card(turned_off, "cloudru", MODEL)["search"]
                            and card(turned_off, "cloudru", model_id)["search"], "Отзыв затронул другую модель")
                    again = control.toggle(card(turned_off, "cloudru", MODEL), True)
                    require(card(again, "cloudru", MODEL)["search"], "Повторное включение не применилось")
                finally:
                    search.release.set()
                require(not active.result() and search.calls == before, "Строка отозванного поиска отправилась")
            bench.deny(packet)
            bench.accept(bench.issue())
            second_off = control.toggle(card(control.command(), "cloudru", model_id), False)
            require(not card(second_off, "cloudru", model_id)["search"], "Отзыв второй модели")
            bench.deny(bench.issue(alias=check_connections.SECOND))
            pending = bench.issue()
            saved = card(control.command(), "cloudru", MODEL)
            print("PASS  галочка для пары, повторный поиск, отмена вызова и отзыв активного разрешения")

        with check_connections.service(dll, state, model, search) as bench:
            control = Control(bench, model, search)
            restarted = control.command()
            first = card(restarted, "cloudru", MODEL)
            require(first["search"] and not card(restarted, "cloudru", model_id)["search"]
                    and first["token"] != saved["token"], "Сохранение разрешения после перезапуска")
            stale = control.toggle(saved, False, "stale")
            require(card(stale, "cloudru", MODEL)["search"], "Старый процесс изменил сохранённое разрешение")
            bench.deny(pending)
            bench.accept(bench.issue())
            bench.deny(bench.issue(alias=check_connections.SECOND))
            old = control.command()
            outdated = card(old, "cloudru", MODEL)
            packet = bench.issue()
            bench.command("rotate")
            model.key = "fixture-rotated"
            changed = control.command()
            require(all(not row["search"] and not row["verified"] and row["answeredAt"] is None
                        for row in cards(changed, "cloudru").values()), "Разрешение или проверка пережили замену ключа")
            control.toggle(outdated, True, "stale")
            bench.deny(packet)
            bench.deny(bench.issue())
            bench.deny(bench.issue(alias=check_connections.SECOND))
            control.toggle(card(control.command(), "cloudru", MODEL), True)
            bench.accept(bench.issue())
        require(search.calls == search.expected, "Лишняя отправка строки имитатору Exa")
        print(f"PASS  перезапуск и замена ключа, вызовов моделей={model.calls}, поисков={search.calls}")


def access_checks(dll, root):
    with check_catalog.providers() as (cloud, sber), \
            check_catalog.catalog_service(dll, root / "access", cloud, sber) as service:
        control = Control(service, cloud, sber)
        initial = control.command()
        row = card(initial, "cloudru", MODEL)
        require(row["probeEffort"] == "none" and card(initial, "sber", check_catalog.OFFLINE)["token"] is None,
                "Выбор усилия или недоступная модель")
        command = "probe-" + row["token"]
        checked = control.command(command, network=True)
        accepted(card(checked, "cloudru", MODEL))
        result = card(checked, "cloudru", MODEL)["probe"]
        require(result["answer"] == "43" and result["inputTokens"] == 5 and result["outputTokens"] == 2 and
                result["elapsedMs"] >= 0 and utc(result["finishedAt"]) and result["error"] is None, "Данные ответа")
        control.command(command, "stale")
        control.command("probe-" + uuid.uuid4().hex, "stale")
        outdated = card(checked, "sber", check_catalog.HIGH)
        current = control.command("reload", network=True)
        control.command("probe-" + outdated["token"], "stale")
        high = card(current, "sber", check_catalog.HIGH)
        require(high["probeEffort"] == "high", "Доступен только high")
        checked = control.command("probe-" + high["token"], network=True)
        accepted(card(checked, "sber", check_catalog.HIGH))
        require(card(checked, "sber", check_catalog.HIGH)["probe"]["effort"] == "high" and
                card(checked, "cloudru", MODEL)["probe"] == result, "Выбор усилия и сохранность ответа после обновления")
        require(cloud.calls == [(MODEL, "none")] and sber.calls == [(check_catalog.HIGH, "high")],
                "Повтор или подмена модели при проверке")
        sber.mode = "timeout"
        sber.waiting.clear()
        sber.cancelled.clear()
        sber.release.clear()
        request_id = uuid.uuid4().hex
        token = card(checked, "sber", check_catalog.PLAIN)["token"]
        with ThreadPoolExecutor(max_workers=1) as pool:
            future = pool.submit(control.command, "probe-" + token, "cancelled", network=True, request_id=request_id)
            try:
                require(sber.waiting.wait(3), "Проверка не дошла до имитатора")
                service.child.stdin.write(("cancel-" + request_id + "\n").encode())
                stopped = card(future.result(timeout=5), "sber", check_catalog.PLAIN)
                require(stopped["probe"]["error"] == "cancelled" and stopped["probe"]["answer"] is None,
                        "Результат отмененной проверки")
                require(sber.cancelled.wait(2), "Проверка продолжилась после отмены")
            finally:
                sber.release.set()
        for failure in (429, "bad-media", 401):
            sber.mode = failure
            token = card(control.command(), "sber", check_catalog.PLAIN)["token"]
            failed = control.command("probe-" + token, "probe_failed", network=True)
            state = card(failed, "sber", check_catalog.PLAIN)
            require(not state["verified"] and state["error"] and state["probe"]["answer"] is None
                    and state["probe"]["error"] == state["error"], "Отказ выдан за подтверждение")
            if failure == 429:
                require(state["error"] == "provider_limit", "Не распознан лимит")
            accepted(card(failed, "cloudru", MODEL))
        require(entry(failed, "sber")["keyRejected"] and len(sber.calls) == 5 and len(cloud.calls) == 1,
                "Проверка доступа смешала ключи или повторила запрос")
        print("PASS  проверка доступа, none и high, устаревшая строка, отмена, 429, неверный ответ и 401")


def probe_session(dll, root):
    state = root / "probe-session"
    marker = "distinct-model-answer"
    with check_catalog.providers() as (cloud, sber):
        with check_catalog.catalog_service(dll, state, cloud, sber) as service:
            control = Control(service, cloud, sber)

            def check(mock, outcome="ok"):
                token = card(control.command(), mock.provider, check_catalog.PLAIN)["token"]
                result = control.command("probe-" + token, outcome, network=True)
                return card(result, mock.provider, check_catalog.PLAIN)["probe"]

            cloud.reply = marker
            first = check(cloud)
            sber.reply = "104"
            sber.mode = "no-counters"
            other = check(sber)
            require(first["answer"] == marker and other["answer"] == "104" and
                    other["inputTokens"] is None and other["outputTokens"] is None, "Ответ или пропущенные счетчики")
            sber.mode = "ready"
            page = control.command("reload", network=True)
            require(card(page, "cloudru", check_catalog.PLAIN)["probe"] == first and
                    card(page, "sber", check_catalog.PLAIN)["probe"] == other, "Смешались одинаковые модели")
            sber.mode = 429
            failure = check(sber, "probe_failed")
            require(failure["answer"] is None and failure["error"] == "provider_limit", "Старый ответ после отказа")
            sber.mode = "ready"
            require(check(sber)["answer"] == "104", "Повтор после отказа")
            sber.mode = "zero-counters"
            counted = check(sber)
            require(counted["inputTokens"] == 0 and counted["outputTokens"] == 0, "Нулевые счетчики пропали")
            sber.mode = "ready"
            service.command("rotate-sber")
            sber.key += "-rotated"
            page = control.command("reload", network=True)
            require(card(page, "sber", check_catalog.PLAIN)["probe"] is None and
                    card(page, "cloudru", check_catalog.PLAIN)["probe"] == first, "Ответ после смены ключа")
        require(all(marker.encode() not in f.read_bytes() for f in state.rglob("*") if f.is_file()),
                "Ответ записан в файлы службы")
        sber.key = "fixture-sber"
        with check_catalog.catalog_service(dll, state, cloud, sber) as service:
            page = Control(service, cloud, sber).command()
            require(card(page, "cloudru", check_catalog.PLAIN)["probe"] is None, "Ответ сохранился между запусками")
    print("PASS  отдельные ответы, пропущенные счетчики, замена ключа и чистая проверка после перезапуска")


def model_commands(dll, root):
    home = root / "cli"
    state = home / "Library/Application Support/Agent Model Integrator"
    state.parent.mkdir(mode=0o700, parents=True)
    with check_catalog.providers() as (cloud, sber), \
            check_catalog.catalog_service(dll, state, cloud, sber) as service:
        env = dict(HOME=str(home), CFFIXED_USER_HOME=str(home), AMI_PORT=str(service.port), TMPDIR=str(home) + "/",
                   PATH=os.defpath, DOTNET_CLI_HOME=str(home), DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1")

        def run(*args, ok=True, question="fixture-question"):
            result = subprocess.run([shutil.which("dotnet"), Path(dll).with_name("ami.dll"), *args],
                                    cwd=home, env=env, input=question, capture_output=True, text=True, timeout=12)
            require(result.returncode == (0 if ok else 1), "Код завершения команды AMI")
            check_catalog.safe([result.stdout, result.stderr], service)
            if ok:
                require(not result.stderr, "Лишняя диагностика CLI")
                return json.loads(result.stdout)
            require(not result.stdout and "AMI:" in result.stderr and "fixture-question" not in result.stderr,
                    "Содержимое отказа CLI")
            return result.stderr

        with request(service.port, service.route + "/catalog") as response:
            require(run("catalog") == json.load(response), "Расхождение каталога HTTP и CLI")
        for mock, level in ((cloud, "none"), (sber, "high")):
            mock.reply = mock.provider + "-answer"
            model = check_catalog.PLAIN if mock is cloud else check_catalog.HIGH
            result = run("ask", mock.provider, model, level)
            require(result["status"] == "completed" and result["output"][0]["content"][0]["text"] == mock.reply
                    and mock.calls == [(model, level)], "Выбран другой маршрут CLI")
        run("ask", "sber", check_catalog.PLAIN, "none")
        for level in ("none", "high"):
            run("ask", "sber", sber.models[0]["id"], level)
            require(sber.calls[-1] == (sber.models[0]["id"], level), "CLI потерял уровень модели")
        before = counts(cloud, sber)
        for provider, model, level in (("missing", MODEL, "none"), ("sber", "unknown", "none"),
                                       ("cloudru", check_catalog.OFFLINE, "none"), ("sber", check_catalog.HIGH, "none")):
            run("ask", provider, model, level, ok=False)
        run("ask", "sber", check_catalog.PLAIN, "none", ok=False, question="")
        run("ask", "sber", check_catalog.PLAIN, ok=False)
        require(before == counts(cloud, sber), "Лишняя отправка CLI при отказе")
        cloud.mode = 429
        require("429" in run("ask", "cloudru", MODEL, "none", ok=False), "CLI скрыл ограничение")
        service.command("remove-sber")
        run("ask", "sber", check_catalog.PLAIN, "none", ok=False)
        require(len(cloud.calls) == 2 and len(sber.calls) == 4 and sber.calls[1] == (check_catalog.PLAIN, "none"),
                "Скрытая отправка или подмена CLI")
        print("PASS  команды catalog и ask, совпадающие ID, неверный выбор, лимит и удаление ключа")


def model_settings(dll, root):
    state = root / "model-settings"
    model = check_sber.SBER37
    unknown = check_sber.UNKNOWN

    def edit(data, identity, value, outcome="ok"):
        token = card(data, "sber", identity)["token"]
        content = json.dumps(value) if value is not None else "reset"
        return control.command("model-" + token + "-" + content, outcome)

    def published():
        return {row["slug"]: row for row in service.catalog()["models"]}

    with check_sber.providers() as (cloud, sber):
        with check_catalog.catalog_service(dll, state, cloud, sber, only="studio") as service:
            control = Control(service, cloud, sber)
            aliases, _ = check_sber.catalog(service, cloud, sber)
            original = published()
            page = control.command()
            for invalid in (dict(window=200000, threshold=190001), dict(window=0), dict(window=1000001),
                            dict(threshold=1), dict(window=200000, threshold=-1), dict(window=1.5)):
                page = edit(page, model, dict(mode="default", **invalid), "failed")
            require(published() == original, "Изменения после отказа настройки")
            previous = page
            page = edit(page, model, dict(mode="default", window=200000, threshold=150000))
            page = edit(previous, model, None, "stale")
            page = edit(page, unknown, dict(mode="default", window=8192), "failed")
            page = edit(page, unknown, dict(mode="text", window=8192, threshold=4096))
            row = card(page, "sber", unknown)
            require(row["available"] and not row["verified"], "Ложная проверка доступа при настройке")
            control.toggle(row, True, "failed")
            page = control.command("reload", network=True)
            active = published()
            slug, = set(active) - set(original)
            require(not active[slug]["supports_search_tool"] and active[slug]["context_window"] == 8192
                    and active[slug]["auto_compact_token_limit"] == 4096, "Новый профиль в Codex")
            for alias in original:
                if alias != aliases[model]:
                    require(original[alias] == active[alias], "Изменена соседняя модель")
            changed = active[aliases[model]]
            require(changed["context_window"] == 200000 and changed["auto_compact_token_limit"] == 150000,
                    "Пользовательский порог после обновления каталога")
            text = check_sber.payload(sber, slug, tools=[check_sber.TOOL], tool_choice="auto")
            reply, _ = check_sber.response(service, text)
            require(reply["output"][0]["content"][0]["text"] == "61", "Текст через новый профиль")
        file = state / "model-settings.json"
        require(file.stat().st_mode & 0o777 == 0o600 and sber.key not in file.read_text(),
                "Неверные права или ключ в настройках модели")
        with check_catalog.catalog_service(dll, state, cloud, sber, only="studio") as service:
            control = Control(service, cloud, sber)
            require(published() == active, "Потеря настроек после перезапуска")
            page = edit(control.command(), model, None)
            require(published()[aliases[model]] == original[aliases[model]], "Сброс порога")
            page = edit(page, unknown, dict(mode="tools", window=8192))
            require(published()[slug]["supports_search_tool"], "Ручная настройка функций")
            page = control.toggle(card(page, "sber", unknown), True)
            page = edit(page, unknown, None, "failed")
            page = control.toggle(card(page, "sber", unknown), False)
            page = edit(page, unknown, None)
            require(published() == original, "Отмена ручной активации")
            edit(page, unknown, dict(mode="text", window=8192))
            service.command("rotate-sber")
            sber.key += "-rotated"
            page = control.command("reload", network=True)
            require(published() == original and not card(page, "sber", unknown)["settings"]["custom"],
                    "Возврат старого режима с другим ключом")
    # один ID у двух подключений, затем источник ограничивает права
    with check_catalog.providers() as (cloud, sber), check_catalog.catalog_service(
            dll, root / "paired", cloud, sber) as service:
        control = Control(service, cloud, sber)
        page = control.command()
        shared = check_catalog.HIGH
        require(card(page, "sber", check_catalog.OFFLINE)["settings"] is None, "Настройка запрещенной модели")
        page = edit(page, shared, dict(mode="default", window=8193), "failed")
        page = edit(page, shared, dict(mode="default", window=6000, threshold=4400))
        require(card(page, "cloudru", shared)["settings"]["current"]["window"] == 8192 and
                card(page, "sber", shared)["settings"]["current"]["window"] == 6000, "Общий ID двух поставщиков")
        control.toggle(card(page, "sber", shared), True)
        source = next(item for item in sber.models if item["id"] == shared)
        source.update(context_window=4000, supports_tools=False)
        page = control.command("reload", network=True)
        row = card(page, "sber", shared)
        require(not row["search"] and row["settings"]["current"]["window"] == 4000, "Новое ограничение API")
        del source["efforts"]
        page = control.command("reload", network=True)
        page = edit(page, shared, dict(mode="tools", window=4000), "failed")
        require(not card(page, "sber", shared)["available"], "Игнорирование запрета функций")
        page = edit(page, shared, dict(mode="text", window=4000))
        source["available"] = False
        page = control.command("reload", network=True)
        require(card(page, "sber", shared)["settings"] is None and not card(page, "sber", shared)["available"],
                "Локальный режим обошел отказ провайдера")
    print("PASS  настройка окна и порога, отдельный ID, режимы, сброс, перезапуск и замена ключа")


def publication(dll, root):
    state = root / "publication"
    state.mkdir(mode=0o700)
    user = "user-" + uuid.uuid4().hex
    config = dict(Name="Demo", Address="https://third.example/v1/", ManualModel=None)
    binding = state / "connections.json"
    binding.write_text(json.dumps({user: dict(Revision=str(uuid.uuid4()), Grants=[], Custom=config)}))
    binding.chmod(0o600)
    private = "local-owner-only"
    model = "demo-000"

    def batch(data, enabled, outcome="ok"):
        return control.command(("batch-on-" if enabled else "batch-off-") + entry(data, user)["batchToken"], outcome)

    def save(data, **values):
        row = card(data, user, model)
        value = dict(row["settings"]["current"], **values)
        return control.command("model-" + row["token"] + "-" + json.dumps(value))

    def menu():
        models = service.catalog()["models"]
        require(private not in str(models), "Заметка в меню клиента")
        return {row["slug"] for row in models if row["display_name"].startswith("Demo · ")}

    with check_sber.providers() as (cloud, sber), check_sber.providers() as (third, other):
        third.key = "fixture-custom-one"
        third.models = tuple(f"demo-{n:03d}" for n in range(131))
        third.metadata = {key: dict(display_name="Same title") for key in (model, "demo-099")}
        third.reply[model] = "67"
        third.expected_model = model
        third.excluded = private
        with check_catalog.catalog_service(dll, state, cloud, sber, "studio", third=third) as service:
            control = Control(service, cloud, sber, third)
            initial = control.command()
            current = card(initial, user, model)["settings"]["current"]
            require(not current["enabled"] and current["mode"] == "tools" and not menu(), "Начальный выбор")
            require(current["showProvider"] and not current["menuName"], "Исходная подпись")
            require(card(initial, user, model)["sharedName"], "Совпадение с моделью на другой странице")
            other_page = control.view(provider=user, query="demo-099")
            require(card(other_page, user, "demo-099")["sharedName"], "Поиск скрыл совпадающее имя")
            other_models = service.catalog()["models"]
            found = control.view(provider=user, query="demo-00")
            batch(initial, True, "stale")
            page = batch(found, True)
            require(len(menu()) == 10, "Включение только найденных по всем страницам")
            page = batch(control.view(provider=user), True)
            require(len(menu()) == 131 and entry(page, user)["pages"] == 27, "Выбор 131 модели")
            titles = {row["display_name"] for row in service.catalog()["models"]}
            require({"Demo · demo-000", "Demo · demo-099"} <= titles, "Нужны различимые подписи у разных ID")
            page = save(page, menuName="Short", showProvider=False)
            another = card(page, user, "demo-001")
            value = dict(another["settings"]["current"], menuName="Short", showProvider=False)
            page = control.command("model-" + another["token"] + "-" + json.dumps(value))
            pair = {row["slug"]: row["display_name"] for row in service.catalog()["models"]
                    if row["display_name"].startswith("Short")}
            require(set(pair.values()) == {"Short", "Short · 2"} and len(pair) == 2, "Повтор личного имени")
            page = save(page, menuName="", showProvider=True)
            file = state / "model-settings.json"
            before_failure = service.catalog()["models"]
            file.chmod(0o644)
            try:
                batch(page, False, "failed")
                require(service.catalog()["models"] == before_failure, "Частичная запись при ошибке")
            finally:
                file.chmod(0o600)
            page = batch(control.command(), False)
            require(not menu() and service.catalog()["models"] == other_models, "Затронут соседний провайдер")
            page = save(page, enabled=True, note=private, window=8192, threshold=5000)
            slug, = menu()
            require(slug in pair, "Подпись изменила маршрут")
            page = save(page, menuName="Короткое имя", showProvider=False)
            def title():
                return next(row["display_name"] for row in service.catalog()["models"] if row["slug"] == slug)
            require(title() == "Короткое имя", "Скрытие провайдера")
            page = control.view(provider=user, query="короткое")
            require(list(cards(page, user)) == [model], "Поиск личной подписи")
            page = save(page, menuName="", showProvider=True)
            require(title() == "Demo · demo-000", "Возврат исходного имени")
            page = control.view(provider=user)
            page = control.toggle(card(page, user, model), True)
            require(card(page, user, model)["search"], "Нет разрешения Exa")
            page = save(page, applications=[])
            require(not menu() and card(page, user, model)["suspended"], "Доступ без получателей")
            check_sber.rejected(service, third, check_sber.payload(third, slug, stream=False), 400, "unsupported_model")
            page = batch(control.view(provider=user, withNotes=True), False)
            page = batch(page, True)
            require(not menu() and entry(page, user)["matches"] == 1, "Список клиентов потерян")
            page = save(page, applications=["codex"])
            require(menu() == {slug} and not card(page, user, model)["suspended"], "Возврат выбранного клиента")
            page = control.view(provider=user, query="OWNER-ONLY", withNotes=True, filter="enabled")
            require(list(cards(page, user)) == [model], "Поиск по заметке вместе с фильтрами")
            with request(service.port, service.route + "/catalog") as result:
                require(private not in result.read().decode(), "Заметка в каталоге")
            page = save(page, menuName="Демо")
            check_sber.call(service, third, model, slug)
        with check_catalog.catalog_service(dll, state, cloud, sber, "studio", third=third) as service:
            control = Control(service, cloud, sber, third)
            page = control.view(provider=user, withNotes=True)
            current = card(page, user, model)["settings"]["current"]
            require(menu() == {slug} and current["threshold"] == 5000 and current["note"] == private, "Перезапуск")
            require(title() == "Demo · Демо" and current["menuName"] == "Демо", "Имя после перезапуска")
            page = save(page, note="")
            require(entry(page, user)["matches"] == 0 and menu() == {slug}, "Очистка заметки")
    print("PASS  131 модель, фильтры, общий и адресный выбор, отзыв, отказ записи, заметка и перезапуск")


def run(dll):
    with tempfile.TemporaryDirectory(prefix="ami-dashboard-") as folder:
        root = Path(folder).resolve()
        access_checks(dll, root)
        probe_session(dll, root)
        model_settings(dll, root)
        publication(dll, root)
        model_commands(dll, root)
        regular(dll, root)
        cancel_reload(dll, root)
        paged(dll, root)
        studio(dll, root)
        connection_permissions(dll, root)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    args = parser.parse_args()
    try:
        require(args.dll.is_file(), "Отсутствует тестовая сборка")
        run(str(args.dll.resolve()))
    except Exception as error:
        message = str(error) if type(error) is AssertionError else type(error).__name__
        print("FAIL  " + message)
        raise SystemExit(1) from None


if __name__ == "__main__":
    main()
