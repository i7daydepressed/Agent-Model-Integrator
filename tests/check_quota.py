"""Общая минута Sber AI Studio. Время двигается только по команде стенда."""

import argparse
import json
from pathlib import Path
import tempfile

from check_catalog import catalog_service, pending, safe
from check_sber import Provider, SBER708, SBER37, call, payload, providers
from check_service import ALIAS, MODEL, request, require


class Studio(Provider):
    def do_GET(self):
        if not getattr(self.server, "split", False):
            return super().do_GET()
        self.authorize()
        self.server.reads += 1
        if self.path == "/v1/models":
            self.json_reply(200, dict(data=[dict(id=SBER708)], has_more=True, next_cursor="small"))
        else:
            require(self.path == "/v1/models?after=small", "Переход на следующую страницу")
            self.json_reply(200, dict(data=[dict(id=SBER37)], has_more=False))

    def do_POST(self):
        if isinstance(self.server.mode, tuple):
            self.authorize()
            self.read_request()
            status, code, header = self.server.mode
            data = json.dumps(dict(error=dict(code=code, message=self.server.key))).encode()
            self.send_response(status)
            if header is not None:
                self.send_header("Retry-After", header)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)
            return
        if self.headers.get_all("Authorization") != ["Bearer fixture-peer"]:
            return super().do_POST()
        size = int(self.headers["Content-Length"])
        require(self.path == "/v1/chat/completions" and 0 < size <= 4096, "Адрес и размер второго подключения")
        data = json.loads(self.rfile.read(size))
        require(data["model"] == "third", "Чужая модель у второго ключа")
        self.server.calls.append(("third", "limit", 0))
        self.json_reply(429, dict(error=dict(code="rate_limit_exceeded")))


def reasons(dll):
    with tempfile.TemporaryDirectory() as home, providers() as (cloud, sber):
        sber.RequestHandlerClass = Studio
        with catalog_service(dll, Path(home) / "state", cloud, sber, only="studio") as service:
            alias = next(row["slug"] for row in service.catalog()["models"] if "37B" in row["display_name"])
            for status, code, raw, expected, clue in (
                (429, "rate_limit_exceeded", None, "60", "частоту"),
                (429, "rate_limit_exceeded", "7", "7", "частоту"),
                (429, "rate_limit_exceeded", "61", None, "вручную"),
                (429, "rate_limit_exceeded", "bad", None, "вручную"),
                (429, "rate_limit_exceeded", "", None, "вручную"),
                (429, "owner_concurrency_exceeded", None, None, "пользователя"),
                (429, "key_concurrency_exceeded", None, None, "ключом"),
                (429, "quota_exceeded", "1", None, "квота"),
                (429, "unexpected", None, None, "вручную"),
                (429, "rate_limit_exceeded" + "x"*8192, None, None, "вручную"),
                (503, "service_overloaded", "1", None, "перегружен"),
                (503, "service_unavailable", None, None, "минуту"),
                (503, "state_unavailable", None, None, "минуту"),
                (502, "upstream_error", None, None, "минуту"),
            ):
                before = sber.connections
                sber.mode = (status, code, raw)
                with request(service.port, service.route + "/responses", status, payload(sber, alias)) as reply:
                    data = json.load(reply)
                    safe(data, service)
                    require(reply.getheader("Retry-After") == expected and clue in data["error"]["message"],
                            f"Причина {code[:32]} и задержка {raw!r}")
                require(sber.connections == before + 1, "Повтор без команды клиента")
            print("PASS  Sber, причины 429/502/503 и время повтора")


def run(dll, mode):
    with tempfile.TemporaryDirectory() as home, providers() as (cloud, sber):
        sber.RequestHandlerClass = Studio
        sber.split = mode == "pages"
        with catalog_service(dll, Path(home) / "state", cloud, sber, only="quota") as service:
            cards = service.catalog()["models"]

            def alias(name):
                return next(row["slug"] for row in cards if row["display_name"].endswith(name))

            sber_alias = alias("Sber AI Studio · GigaChat 4 708B")
            small_alias = alias("Sber AI Studio · GigaChat 4 37B")
            peer = payload(sber, alias("Peer · Third"))
            pages = 2 if sber.split else 1
            require(sber.reads == pages and not sber.calls, "Первые обращения в AI Studio")
            service.command("half")
            for index in range(25 - pages):
                model, route = (SBER708, sber_alias) if index % 2 == 0 else (SBER37, small_alias)
                call(service, sber, model, route)
            require(sber.connections == 25 and len(sber.calls) == 25 - pages, "Каталог и две модели")
            def deferred():
                with request(service.port, service.route + "/catalog") as result:
                    rows = json.load(result)["providers"]
                return [row["provider_id"] for row in rows if row["refresh_deferred"]]

            require(not deferred(), "Исходное состояние обновления")
            before = service.catalog()
            service.command("refresh-sber")
            require(sber.connections == 25 and service.catalog() == before, "Каталог потерян при занятой квоте")
            require(deferred() == ["sber"], "Пропуск обновления не показан")
            body = payload(sber, sber_alias) if mode == "rotate" else peer
            with pending(service, body) as client:
                service.command("waiting")
                service.command("refresh-sber")
                require(service.catalog() == before, "Обновление затронуло ожидающую отправку")
                service.command("edge")
                call(service, cloud, MODEL, ALIAS)
                require(sber.connections == 25, "Отправка до 60 секунд")
                if mode == "cancel":
                    client.close()
                    service.command("idle")
                    service.command("minute")
                else:
                    if mode == "rotate":
                        service.command("rotate-sber")
                    service.command("tick")
                    with client.getresponse() as result:
                        status, code = ((503, "provider_not_configured") if mode == "rotate"
                                        else (429, "provider_limit"))
                        require(result.status == status and json.load(result)["error"]["code"] == code,
                                "Результат отложенной отправки")
            if mode == "cancel":
                require(sber.connections == 25, "Отмена до отправки")
                service.command("refresh-sber")
                require(sber.reads == 2 and not deferred() and len(sber.calls) == 24, "Успешное обновление после отмены")
            elif mode == "pages":
                require(sber.connections == 26 and sber.calls[-1][0] == "third", "Учёт второй страницы")
            elif mode == "release":
                require(sber.connections == 26 and sber.calls[-1][0] == "third", "Не тот 26-й запрос")
                # отказ тоже израсходовал место, остальные 24 отправки были на полсекунды позже
                with pending(service, payload(sber, sber_alias)) as following:
                    service.command("waiting")
                    require(sber.connections == 26, "Окно сбросили целиком или вернули место после 429")
                    following.close()
                    service.command("idle")
            else:
                require(sber.connections == 25 and not deferred(), "Смена ключа при ожидании")
                # неотправленное обращение не расходует освободившееся место
                with pending(service, peer) as following, following.getresponse() as result:
                    require(result.status == 429 and sber.connections == 26, "Место потеряно при смене ключа")
            print(f"PASS  Sber, {mode}, GET={sber.reads}, POST={len(sber.calls)}, Cloud.ru POST={len(cloud.calls)}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dll", type=Path)
    args = parser.parse_args()
    reasons(str(args.dll.resolve()))
    for scenario in ("cancel", "release", "rotate", "pages"):
        run(str(args.dll.resolve()), scenario)
