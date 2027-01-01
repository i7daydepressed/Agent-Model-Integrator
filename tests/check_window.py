"""Настоящее окно 025 и дочерняя служба с локальными поставщиками, без рабочих настроек."""

import json
import os
from pathlib import Path
import select
import shlex
import shutil
import subprocess
import tempfile
from types import SimpleNamespace

from check_sber import SBER37, SBER708, catalog, call, payload, providers, response
from check_service import ALIAS, MODEL, check_free, free_port, prefix, request, require


def custom_flow(root, dll, state, child, third, other, expect, advance):
    import probe_catalog_codex as probe
    from check_catalog import catalog_service
    from check_sber import marker

    def custom():
        with request(child.port, child.route + "/catalog") as result:
            body = json.load(result)
        row, = [item for item in body["providers"] if item["provider_id"].startswith("user-")]
        require("fixture-" not in str(body) and ".example" not in str(body), "Частные данные в каталоге")
        return row

    def chat(service, binary, folder, wanted=None):
        entry, = [row for row in service.catalog()["models"] if row["display_name"] == "Проба"]
        slug = entry["slug"]
        require(slug != ALIAS and (wanted is None or slug == wanted), "Уникальная стабильная модель")
        if not binary.is_file() or not Path(probe.SANDBOX).is_file():
            print("SKIP  Исполняемый файл Codex или sandbox отсутствует. Проверяем /responses напрямую.")
            call(service, third, MODEL, slug)
            return slug
        options = probe.profile(folder, service)
        with probe.app(probe.sandbox(binary.resolve(), folder, service.port), options) as client:
            require(client.models()[slug] == ("Проба", "none", ("none",)), "Имя без провайдера и выбор effort")
            client.turn(options["cwd"], slug, "none", marker(third) + " synthetic", "67")
        print("PASS  Подключённый из окна API ответил в Codex · " + folder.name)
        return slug

    expect(b"custom-cancel")
    require(third.connections == other.connections == 0, "Отмена отправила ключ")
    advance()
    expect(b"custom")
    row = custom()
    identifier = row["provider_id"]
    require(row["status"] == "ready" and row["models"][0]["id"] == MODEL and not third.calls and
            third.reads == 1 and other.connections == 0, "Получение каталога без генерации")
    require(not any(m["display_name"].startswith("Учебный API · ") or m["display_name"] == "Проба" for m in child.catalog()["models"]),
            "Новый каталог опубликован до выбора модели")
    advance()
    expect(b"custom-on")
    slug = chat(child, probe.STANDALONE, root / "third-cli")
    # отдельный процесс восстанавливает тестовое хранилище по тем же настройкам
    restart = root / "restart-custom"
    restart.mkdir(mode=0o700)
    shutil.copy2(state / "connections.json", restart)
    shutil.copy2(state / "model-settings.json", restart)
    with providers() as (first, second), catalog_service(dll, restart, first, second, "studio", third=third) as fresh:
        chat(fresh, probe.DESKTOP, root / "third-desktop", slug)
    require(third.calls == [(MODEL, "codex", 0)] * 2 and third.reads == 2, "Ответы на двух запусках")
    before = third.connections
    for step, issue, status in ((b"custom-other", 404, "no_catalog"), (b"manual", 404, "ready"),
                                (b"denied", 401, "access_denied"), (b"invalid", 200, "incompatible"),
                                (b"redirect", 307, "redirected")):
        other.issue = issue
        advance()
        expect(step)
        row = custom()
        require(row["status"] == status and row["provider_id"] == identifier,
                "Состояние подключения " + step.decode() + " · " + row["status"])
        if step == b"manual":
            require([m["id"] for m in row["models"]] == ["manual-model"], "Точный ID без каталога")
        else:
            require(all(m["unavailable_reason"] in ("access_denied", "stale") for m in row["models"]),
                    "Модель доступна после отказа")
        require(not any(m["slug"] == slug for m in child.catalog()["models"]), "Старый адрес в меню")
    require(other.reads == 5 and not other.calls and third.connections == before, "Перенаправление ключа")
    advance()
    print("PASS  Свой API из окна, ответ, повторный запуск, смена получателя, ручной ID, отказы и перенаправление")



def check(root, dll, icon):
    profile = Path(tempfile.mkdtemp(prefix="ami-window-", dir=root)).resolve()
    state = profile / "Library/Application Support/Agent Model Integrator"
    state.parent.mkdir(parents=True, mode=0o700)
    service = root / "profiles/Service"
    service.mkdir(mode=0o700)
    launcher = service / "ami"
    dotnet = shutil.which("dotnet")
    launcher.write_text("#!/bin/sh\nexec " + shlex.join([dotnet, str(dll), "catalog"]) + "\n")
    launcher.chmod(0o700)
    shutil.copyfile(icon, root / "profiles/AMI.png")
    port = free_port()
    with providers() as (cloud, sber), providers() as (third, other):
        third.key, other.key = "fixture-custom-one", "fixture-custom-two"
        third.mode, third.reply[MODEL], third.capabilities = "codex", "67", True
        other.issue = 404
        other.target = f"http://127.0.0.1:{third.server_port}/v1/models"
        env = dict(HOME=str(profile), CFFIXED_USER_HOME=str(profile), TMPDIR=str(profile) + "/",
                   CODEX_HOME=str(profile / ".codex"), AMI_PORT=str(port), PATH=os.defpath,
                   AMI_TEST_THIRD=str(third.server_port), AMI_TEST_OTHER=str(other.server_port),
                   DOTNET_CLI_HOME=str(profile), DOTNET_NOLOGO="1", AMI_TEST_STATE=str(state), AMI_TEST_KEY_ERROR="1",
                   AMI_TEST_ONLY="studio", AMI_TEST_CLOUD=str(cloud.server_port), AMI_TEST_SBER=str(sber.server_port))
        timed = os.environ.get("AMI_TEST_KEY_TIMEOUT") == "1"
        if timed:
            env["AMI_TEST_KEY_TIMEOUT"] = "1"
        with subprocess.Popen([dotnet, root / "profiles/Ami.ProfileTests.dll", "dashboard"], cwd=profile, env=env,
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, bufsize=0) as app:
            def expect(step):
                timeout = 145 if timed and step == b"closed-keys" else 15
                ready = select.select([app.stdout], [], [], timeout)[0]
                value = app.stdout.readline(100).strip() if ready else b""
                if timed and step == b"closed-keys":
                    require(value.startswith(b"locked-ms="), "Нет отметки закрытия окна ключей")
                    elapsed = int(value.removeprefix(b"locked-ms="))
                    print("Время до закрытия окна ключей, мс", elapsed, flush=True)
                    require(120000 <= elapsed <= 130000, "Окно должно закрыться автоматически через две минуты")
                    ready = select.select([app.stdout], [], [], 12)[0]
                    value = app.stdout.readline(100).strip() if ready else b""
                require(value == step, "Окно AMI, этап " + step.decode())

            try:
                expect(b"cancelled")
                require(not cloud.calls and not sber.calls, "Отмена до отправки обратилась к провайдеру")
                sber.mode = "probe"
                app.stdin.write(b"continue\n")
                expect(b"first")
                require(not cloud.calls and sber.calls == [(SBER37, "probe", 0)], "Подмена модели проверки")
                require(cloud.reads == 2 and sber.reads == 2, "Одна загрузка каталогов при старте и одна по кнопке")
                route = prefix(state)

                def models():
                    with request(port, route + "/models") as result:
                        return json.load(result)
                child = SimpleNamespace(port=port, route=route, catalog=models)
                aliases, _ = catalog(child, cloud, sber)
                call(child, cloud, MODEL, ALIAS)
                app.stdin.write(b"continue\n")
                expect(b"hidden")
                call(child, cloud, MODEL, ALIAS)
                sber.mode = 429
                error, _ = response(child, payload(sber, aliases[SBER37]), 429)
                require(error["error"]["code"] == "provider_limit", "Причина 429")
                sber.mode = "probe-limit"
                app.stdin.write(b"continue\n")
                expect(b"retry")
                require(len(sber.calls) == 3 and sber.calls[-1] == (SBER37, "probe-limit", 0), "Отказ при повторе")
                sber.mode = "probe"
                app.stdin.write(b"continue\n")
                expect(b"reject")
                require(len(sber.calls) == 4 and sber.calls[-1] == (SBER37, "probe", 0), "Повтор после 429")
                sber.mode = "invalid-key"
                error, _ = response(child, payload(sber, aliases[SBER37]), 401)
                require(error["error"]["code"] == "provider_auth", "Причина 401")
                app.stdin.write(b"continue\n")
                expect(b"recover")
                sber.mode = "text"
                call(child, sber, SBER708, aliases[SBER708])
                app.stdin.write(b"continue\n")
                custom_flow(root, dll, state, child, third, other, expect, lambda: app.stdin.write(b"continue\n"))
                expect(b"closed-keys")
                aliases, _ = catalog(child, cloud, sber)
                call(child, sber, SBER37, aliases[SBER37])
                call(child, cloud, MODEL, ALIAS)
                app.stdin.write(b"continue\n")
                expect(b"passed")
                require(app.wait(timeout=8) == 0, "Выход из окна")
                require(b"fixture-" not in app.stdout.read(), "Учебный ключ в диагностике окна")
            finally:
                if app.poll() is None:
                    app.kill()
                    app.wait(timeout=5)
        require(cloud.reads == 3 and sber.reads == 3, "Лишнее обновление каталогов")
        require(len(cloud.calls) == 3 and len(sber.calls) == 7, "Лишняя отправка из окна")
    for path in state.rglob("*"):
        if path.is_file():
            require(b"fixture-" not in path.read_bytes(), "Учебный ключ в файлах службы")
    if timed:
        print("PASS  Окно закрылось через две минуты, ввод очищен, повторный вход выполнен")
    check_free(port)
    print("PASS  Окно Avalonia, обновление, разрешение, скрытие окна, 429, отказ ключа и оба провайдера после закрытия ключей")
    return profile
