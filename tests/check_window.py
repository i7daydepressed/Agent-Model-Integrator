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
    with providers() as (cloud, sber):
        env = dict(HOME=str(profile), CFFIXED_USER_HOME=str(profile), TMPDIR=str(profile) + "/",
                   CODEX_HOME=str(profile / ".codex"), AMI_PORT=str(port), PATH=os.defpath,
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
