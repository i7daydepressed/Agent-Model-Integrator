"""Проверяет два входа AMI и исходящий HTTPS к локальному имитатору Exa."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import http.client
import json
import socket
import time
from urllib.parse import urlsplit

from check_responses import correct_text, exchange, request
from fixture_search import LONG_EXCERPT, PROTOCOL, QUERY, SECOND_URL, SOURCE_URL, UPSTREAM_MARKER


CLIENT_MARKER = "AMI_FIXTURE_SEARCH_PRIVATE"
ENDPOINTS = {"mcp": "/mcp", "native": "/alpha/search"}
HEADERS = {"X-Codex-Turn-Metadata": CLIENT_MARKER, "Cookie": "fixture=" + CLIENT_MARKER}
DENIED = "нет разового разрешения"
INVALID = "без дополнительных команд и фильтров"
UNAVAILABLE = "подтвержденный источник от Exa не удалось"
TIMEOUT = "Истекло время ожидания Exa"


def require(condition, name):
    if not condition:
        raise AssertionError(name)


def check_excerpt(text, limit, group):
    _, title, url, serialized_excerpt = text.split("\n", 3)
    excerpt = json.loads(serialized_excerpt)
    require((title, url) == ("Synthetic source", SOURCE_URL), f"{group}: заголовок и адрес")
    require(len(excerpt.encode("utf-16-le")) == 2 * limit and excerpt.endswith("…")
            and LONG_EXCERPT.startswith(excerpt[:-1]), f"{group}: предел отрывка вместе с многоточием")


def packet(mode, query=QUERY):
    if mode == "mcp":
        return {"jsonrpc": "2.0", "id": "fixture-" + CLIENT_MARKER, "method": "tools/call",
                "params": {"name": "web_search", "arguments": {"query": query},
                           "_meta": {"session": CLIENT_MARKER, "conversation": CLIENT_MARKER}}}
    return {"id": CLIENT_MARKER, "model": "giga4-708b", "commands": {"search_query": [{"q": query}]},
            "settings": {"external_web_access": True, "allowed_callers": ["direct"]},
            "input": [{"role": "user", "content": [{"type": "input_text", "text": CLIENT_MARKER}]}],
            "max_output_tokens": 512}


class SearchProbe:
    def __init__(self, sandbox):
        self.sandbox = sandbox
        self.address = urlsplit(sandbox.base)
        self.scenarios = []
        require(self.address.hostname == "127.0.0.1" and self.address.scheme == "http", "локальный HTTP стенд")

    def fixture(self, control=None):
        conn = http.client.HTTPSConnection("127.0.0.1", self.sandbox.cloud_port, timeout=5, context=self.sandbox.tls)
        with closing(conn):
            if control is None:
                conn.request("GET", "/search-fixture")
            else:
                conn.request("POST", "/search-fixture", json.dumps(control), {"Content-Type": "application/json"})
            with conn.getresponse() as response:
                require(response.status == 200, "управление локальным имитатором поиска")
                return json.loads(response.read(8192))

    def command(self, *args, stdin=None):
        data = self.sandbox.command("docker", "compose", "exec", "-T", "bridge", "ami", *args, stdin=stdin)
        require(QUERY.encode() not in data and CLIENT_MARKER.encode() not in data, "утечка из CLI поиска")
        return data.decode()

    def permit(self, mode):
        result = self.command("search-allow", mode, stdin=(QUERY + "\n").encode())
        require(f"один поиск {mode}" in result, "выдача разового разрешения")

    def no_permission(self):
        require("разрешения на поиск нет" in self.command("search-status"), "разрешение еще доступно")

    def start_request(self, conn, mode, body, headers=None, *, method="POST", path=None):
        sent = {"Host": self.address.netloc, "Content-Type": "application/json", **HEADERS}
        if mode == "mcp":
            sent["MCP-Protocol-Version"] = PROTOCOL
        else:
            sent["Authorization"] = "Bearer ami-loopback"
        sent.update(headers or {})
        data = json.dumps(body, ensure_ascii=False).encode() if isinstance(body, dict) else body
        conn.request(method, path or self.address.path + ENDPOINTS[mode], data, sent)

    def exchange(self, mode, body, headers=None, **options):
        with closing(http.client.HTTPConnection("127.0.0.1", self.address.port, timeout=22)) as conn:
            self.start_request(conn, mode, body, headers, **options)
            with conn.getresponse() as response:
                raw = response.read(65536)
                require(UPSTREAM_MARKER.encode() not in raw, "сырой ответ Exa дошел до клиента")
                # JSON-RPC id MCP отражается в собственном протоколе клиента
                return response.status, json.loads(raw) if raw else None

    def reply(self, mode, body, *, message=None):
        status, document = self.exchange(mode, body)
        require(status == 200 and isinstance(document, dict), "ожидался ответ протокола поиска")
        if mode == "mcp":
            require(document.get("id") == body["id"] and document.get("jsonrpc") == "2.0", "ответ JSON-RPC")
            result = document["result"]
            text = result["content"][0]["text"]
            source = None if result["isError"] is True else SOURCE_URL
            require(result["isError"] is (message is not None), "признак isError")
        else:
            text = document["output"]
            items = document["results"]
            require(len(items) == (message is None), "число источников native")
            source = items[0]["url"] if items else None
            if items:
                require(items[0]["type"] == "text_result" and items[0]["ref_id"], "метаданные источника")
        require(CLIENT_MARKER not in text and SECOND_URL not in text, "личные поля или второй источник в тексте")
        if message is None:
            require(source == SOURCE_URL and SOURCE_URL in text and "недоверенные данные" in text
                    and "Synthetic excerpt" in text, "совпадение ссылки и текста с пометкой")
        else:
            require(message in text and SOURCE_URL not in text and source is None, "ожидался безопасный отказ")
            require("источника нет" in text and "адрес из вопроса" in text, "нет источника при отказе")
            require("Не повторяй запрос" in text and "без нового разрешения пользователя" in text,
                    "запрет повторного поиска без нового разрешения")
        return text

    def verify_counts(self, name, initialize, notify, call, *, cancelled=0):
        actual = self.fixture()
        expected = dict(initialize=initialize, notify=notify, call=call, rejected=0, redirects=0, cancelled=cancelled)
        require(actual == expected, f"{name}: счетчики локального Exa {actual}")
        self.scenarios.append((name, initialize, notify, call))

    def wait(self, field):
        deadline = time.monotonic() + 8
        while time.monotonic() < deadline:
            if self.fixture()[field]:
                return
            time.sleep(0.05)
        raise AssertionError(f"не получено контрольное событие {field}")

    def follow(self):
        response = exchange(self.sandbox.base, json.dumps(request()).encode())
        require(correct_text(response, "43"), "обычный текст после поиска")

    def guards(self):
        self.fixture({"case": "json"})
        self.no_permission()
        for mode in ENDPOINTS:
            self.reply(mode, packet(mode), message=DENIED)
            for headers in ({"Origin": "https://example.invalid"}, {"Host": "example.invalid"},
                            {"Authorization": "Bearer fixture-rejected"}):
                require(self.exchange(mode, packet(mode), headers)[0] == 404, "защита Origin, Host и Authorization")
            require(self.exchange(mode, packet(mode), path=ENDPOINTS[mode])[0] == 404, "защита префикса")
            require(self.exchange(mode, b"{not-json")[0] == 400, "битый JSON")
            require(self.exchange(mode, packet(mode), {"Content-Type": "text/plain"})[0] == 400, "тип тела")
        require(self.exchange("mcp", None, method="GET")[0] == 405, "MCP GET не открывает поток")
        require(self.exchange("mcp", packet("mcp"), {"Authorization": "Bearer ami-loopback"})[0] == 404,
                "маркер штатного входа не разрешен на MCP")
        require(self.exchange("mcp", dict(packet("mcp"), padding="x" * (32 * 1024)))[0] == 413,
                "ограничение размера MCP")
        require(self.exchange("mcp", packet("mcp"), {"MCP-Protocol-Version": "2024-11-05"})[0] == 400,
                "проверка версии MCP")
        require(self.exchange("mcp", dict(packet("mcp"), id=True))[1]["error"]["code"] == -32600,
                "булево id в MCP отклоняется")
        require(self.exchange("mcp", dict(packet("mcp"), method="fixture/unknown"))[1]["error"]["code"] == -32601,
                "неизвестный метод MCP")
        for method, params in (("initialize", {"protocolVersion": PROTOCOL}), ("tools/list", {}),
                               ("notifications/initialized", {})):
            payload = {"jsonrpc": "2.0", "method": method, "params": params}
            if method.startswith("notifications/"):
                require(self.exchange("mcp", payload) == (202, None), "уведомление MCP")
            else:
                status, answer = self.exchange("mcp", dict(payload, id=1))
                require(status == 200 and answer["id"] == 1, "обнаружение MCP")
                result = answer["result"]
                if method == "initialize":
                    require(result["protocolVersion"] == PROTOCOL, "согласование MCP")
                else:
                    require([item["name"] for item in result["tools"]] == ["web_search"], "лишняя функция MCP")
                    description = result["tools"][0]["description"]
                    require("web search" in description.lower() and "разрешенная строка" in description,
                            "обнаружение инструмента по английскому запросу и условие допуска")
        self.verify_counts("guards", 0, 0, 0)

    def allow_and_validate(self):
        self.fixture({"case": "json"})
        self.permit("native")
        self.reply("mcp", packet("mcp"), message=DENIED)
        self.reply("native", packet("native", QUERY + "!"), message=DENIED)
        invalid = (
            dict(packet("native"), commands={"open": SOURCE_URL}),
            dict(packet("native"), commands={"search_query": [{"q": QUERY}, {"q": QUERY}]}),
            dict(packet("native"), commands={"search_query": [{"q": QUERY, "domains": ["example.invalid"]}]}),
            dict(packet("native"), settings={"external_web_access": "indexed", "allowed_callers": ["direct"]}),
            dict(packet("native"), settings={"external_web_access": False, "allowed_callers": ["direct"]}),
            dict(packet("native"), model="fixture-missing"),
        )
        for body in invalid:
            self.reply("native", body, message=INVALID)
        self.verify_counts("mode/query/commands", 0, 0, 0)
        self.reply("native", packet("native"))
        self.reply("native", packet("native"), message=DENIED)
        self.verify_counts("native/json/one-use", 1, 1, 1)
        self.no_permission()
        self.follow()

        self.fixture({"case": "sse"})
        self.permit("mcp")
        self.reply("mcp", packet("mcp", QUERY + "\u200b"), message=INVALID)
        payload = packet("mcp")
        payload["params"]["arguments"]["numResults"] = 2
        self.reply("mcp", payload, message=INVALID)
        text = self.reply("mcp", packet("mcp"))
        check_excerpt(text, 4000, "mcp/sse/one-use")
        self.reply("mcp", packet("mcp"), message=DENIED)
        self.verify_counts("mcp/sse/one-use", 1, 1, 1)
        self.no_permission()
        self.follow()

    def excerpt_lengths(self):
        self.fixture({"case": "long_excerpt"})
        self.permit("native")
        # первый допустимый запрос ниже должен использовать этот же допуск
        short = {"search_query": [{"q": QUERY}], "response_length": "short"}
        invalid = [dict(short, response_length=value) for value in (None, 1000, True, ["short"], "tiny", "Short")]
        invalid.extend((
            dict(short, search_query=[{"q": QUERY}, {"q": QUERY}]),
            dict(short, open=SOURCE_URL),
            dict(short, search_query=[{"q": QUERY, "domains": ["example.invalid"]}]),
        ))
        for commands in invalid:
            self.reply("native", dict(packet("native"), commands=commands), message=INVALID)
        duplicate = json.dumps(dict(packet("native"), commands=short))
        duplicate = duplicate.replace('"response_length": "short"', '"response_length":"short","response_length":"long"')
        require(self.exchange("native", duplicate.encode())[0] == 400, "повтор размера отрывка в JSON")
        self.verify_counts("native/length/invalid", 0, 0, 0)

        for level, limit in (("short", 1000), ("medium", 2000), ("long", 4000), (None, 4000)):
            body = packet("native")
            if level != "short":
                self.fixture({"case": "long_excerpt"})
                self.permit("native")
            if level is not None:
                body["commands"]["response_length"] = level
            text = self.reply("native", body)
            group = "native/length/" + (level or "default")
            check_excerpt(text, limit, group)
            self.reply("native", body, message=DENIED)
            self.verify_counts(group, 1, 1, 1)
            self.no_permission()
            self.follow()

    def failures(self):
        cases = ("quota", "redirect", "wrong_id", "bad_json", "bad_media", "bad_url", "two_cards", "disconnect")
        for index, case in enumerate(cases):
            mode = "mcp" if index % 2 == 0 else "native"
            self.fixture({"case": case})
            self.permit(mode)
            self.reply(mode, packet(mode), message=UNAVAILABLE)
            self.reply(mode, packet(mode), message=DENIED)
            self.verify_counts(case, 1, 1, 1)
            self.no_permission()
            self.follow()
        self.fixture({"case": "hold_call"})
        self.permit("native")
        begin = time.monotonic()
        try:
            self.reply("native", packet("native"), message=TIMEOUT)
        finally:
            self.fixture({"release": True})
        require(13 <= time.monotonic() - begin < 22, "ограниченное ожидание Exa")
        self.reply("native", packet("native"), message=DENIED)
        self.verify_counts("timeout", 1, 1, 1)
        self.no_permission()
        self.follow()

    def interruptions(self):
        for revoke in (True, False):
            self.fixture({"case": "hold_initialize"})
            self.permit("mcp")
            with ThreadPoolExecutor(1) as worker:
                future = worker.submit(self.reply, "mcp", packet("mcp"), message=DENIED if revoke else None)
                try:
                    self.wait("initialize")
                    if revoke:
                        self.command("search-off")
                    else:
                        self.reply("mcp", packet("mcp"), message=DENIED)
                finally:
                    self.fixture({"release": True})
                future.result(timeout=23)
            self.verify_counts("revoke-during-initialize" if revoke else "identical-overlap", 1, 1, int(not revoke))
            self.no_permission()
            self.follow()

        self.fixture({"case": "cancel_initialize"})
        self.permit("native")
        with closing(http.client.HTTPConnection("127.0.0.1", self.address.port, timeout=8)) as conn:
            self.start_request(conn, "native", packet("native"))
            self.wait("initialize")
            conn.sock.shutdown(socket.SHUT_RDWR)
        self.wait("cancelled")
        self.reply("native", packet("native"), message=DENIED)
        self.verify_counts("disconnected-client", 1, 0, 0, cancelled=1)
        self.follow()

    def finish(self):
        self.command("search-off")
        self.no_permission()
        log = self.sandbox.compose("logs", "--no-color", "bridge", "cloud")
        markers = (*self.sandbox.markers, self.address.path.encode(), QUERY.encode(), CLIENT_MARKER.encode(),
                   UPSTREAM_MARKER.encode())
        require(not any(item in log for item in markers), "тестовая строка, данные клиента или Exa в логах")
        print(f"PASS: HTTPS-поиск, групп проверено {len(self.scenarios)}, "
              f"{sum(item[1] for item in self.scenarios)} initialize, "
              f"{sum(item[2] for item in self.scenarios)} notifications, "
              f"{sum(item[3] for item in self.scenarios)} вызовов имитатора Exa; без утечек и повторов", flush=True)


def check_search(sandbox):
    probe = SearchProbe(sandbox)
    probe.guards()
    probe.allow_and_validate()
    probe.excerpt_lengths()
    probe.failures()
    probe.interruptions()
    probe.finish()
