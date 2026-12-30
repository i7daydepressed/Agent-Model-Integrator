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


PROVIDER_FIELDS = {"id", "name", "status", "refreshedAt", "deferred", "keyRejected", "models", "total"}
MODEL_FIELDS = {"id", "name", "available", "verified", "answeredAt", "error", "retryAt", "search", "token",
                "suspended", "unavailableReason", "probeEffort"}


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
        require(isinstance(data, dict) and set(data) == {"outcome", "providers", "page", "pages", "searchLinked"}
                and data["outcome"] == outcome, "Результат действия панели")
        require(type(data["searchLinked"]) is bool and type(data["page"]) is int and type(data["pages"]) is int
                and 0 <= data["page"] < data["pages"], "Страницы или связь клиента поиска")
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
                    and len(provider["models"]) == max(0, min(12, provider["total"] - data["page"] * 12)),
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
    providers = [dict(provider, models=[{key: value for key, value in row.items() if key != "token"}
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
                            for index in range(15))
        with check_catalog.catalog_service(dll, root / "pages", cloud, sber) as service:
            control = Control(service, cloud, sber)
            aliases = check_catalog.catalog(service, cloud, sber)
            for mock in (cloud, sber):
                check_catalog.bind(mock, aliases)
            first = control.command("dashboard-0")
            second = control.command("dashboard-1")
            require(first["page"] == 0 and second["page"] == 1 and first["pages"] == second["pages"] == 2,
                    "Границы страниц")
            require(len(cards(first, cloud.provider)) == 12 and len(cards(second, cloud.provider)) == 7
                    and not cards(second, sber.provider), "Число карточек на каждой странице")
            combined = set(cards(first, cloud.provider)) | set(cards(second, cloud.provider))
            require(combined == {row["id"] for row in cloud.models}
                    and not set(cards(first, cloud.provider)) & set(cards(second, cloud.provider)),
                    "Пропущена или повторена карточка на страницах")
            require(control.command() == second and
                    page_content(control.command("dashboard-999")) == page_content(second),
                    "Текущая и предельная страницы")
            control.command("dashboard-invalid", "failed")
            returned = control.command("dashboard-0")
            require(page_content(returned) == page_content(first), "Возврат на первую страницу")
            control.toggle(card(first, "cloudru", cloud.primary), True, "stale")
            require(not card(control.command(), "cloudru", cloud.primary)["search"], "Токен прежней страницы принят")

            distant = next(iter(cards(second, "cloudru")))
            check_catalog.check_call(service, cloud)
            check_catalog.check_call(service, cloud, distant)
            before_first = control.command("dashboard-0")
            before_second = control.command("dashboard-1")
            accepted(card(before_first, "cloudru", cloud.primary))
            accepted(card(before_second, "cloudru", distant))
            control.command("dashboard-0")
            cloud.mode = 401
            count, other = len(cloud.calls), sber.connections
            failure = check_catalog.post(service, check_catalog.payload(cloud, cloud.slugs[cloud.primary]), 401)
            require(failure["error"]["code"] == "provider_auth" and len(cloud.calls) == count + 1 and
                    sber.connections == other, "401 ушла на другой маршрут или повторилась")
            failed_first = control.command()
            failed_second = control.command("dashboard-1")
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
            recovered_first = control.command("dashboard-0")
            rejected = card(recovered_first, "cloudru", cloud.primary)
            require(all(not entry(page, "cloudru")["keyRejected"] and not entry(page, "sber")["keyRejected"]
                        for page in (recovered_first, recovered_second)) and not rejected["verified"] and
                    rejected["error"] == "provider_auth" and
                    rejected["answeredAt"] == card(before_first, "cloudru", cloud.primary)["answeredAt"],
                    "Ответ другой модели не снял отказ ключа или подтвердил прежнюю модель")
        print("PASS  страницы по 12 моделей, непересекающиеся карточки и чтение без сети")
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
        for model in (check_sber.OMNI, check_sber.UNKNOWN):
            row = card(data, "sber", model)
            require(not row["available"] and not row["verified"] and not row["search"] and
                    row["unavailableReason"] == "capabilities_unknown" and row["token"] is None,
                    "Неподтверждённая модель получила разрешение")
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
        control.command(command, "stale")
        control.command("probe-" + uuid.uuid4().hex, "stale")
        outdated = card(checked, "sber", check_catalog.HIGH)
        current = control.command("reload", network=True)
        control.command("probe-" + outdated["token"], "stale")
        high = card(current, "sber", check_catalog.HIGH)
        require(high["probeEffort"] == "high", "Доступен только high")
        checked = control.command("probe-" + high["token"], network=True)
        accepted(card(checked, "sber", check_catalog.HIGH))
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
                future.result(timeout=5)
                require(sber.cancelled.wait(2), "Проверка продолжилась после отмены")
            finally:
                sber.release.set()
        for failure in (429, "bad-media", 401):
            sber.mode = failure
            token = card(control.command(), "sber", check_catalog.PLAIN)["token"]
            failed = control.command("probe-" + token, "probe_failed", network=True)
            state = card(failed, "sber", check_catalog.PLAIN)
            require(not state["verified"] and state["error"], "Отказ выдан за подтверждение")
            if failure == 429:
                require(state["error"] == "provider_limit", "Не распознан лимит")
            accepted(card(failed, "cloudru", MODEL))
        require(entry(failed, "sber")["keyRejected"] and len(sber.calls) == 5 and len(cloud.calls) == 1,
                "Проверка доступа смешала ключи или повторила запрос")
        print("PASS  проверка доступа, none и high, устаревшая строка, отмена, 429, неверный ответ и 401")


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


def run(dll):
    with tempfile.TemporaryDirectory(prefix="ami-dashboard-") as folder:
        root = Path(folder).resolve()
        access_checks(dll, root)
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
