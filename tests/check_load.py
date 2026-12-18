"""Локальные проверки общего предела, двух очередей, отмены и целостности истории."""

from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait
from contextlib import contextmanager
import hashlib
import http.client
import socket
import time
from urllib.parse import urlsplit

from check_responses import correct_text, dump, exchange, request


def check(condition, reason):
    if not condition:
        raise AssertionError(reason)


@contextmanager
def held(base, alias="fixture-a", *, queued=False):
    address = urlsplit(base)
    conn = http.client.HTTPConnection("127.0.0.1", address.port, timeout=6)
    response = None
    try:
        data = dump(request("PREWAIT" if not queued else "TEXT", model=alias))
        conn.request("POST", address.path + "/responses", data, {"Content-Type": "application/json"})
        if not queued:
            response = conn.getresponse()
            check(response.status == 200, "Не удалось занять место")
            for line in response:
                if b"response.output_text.delta" in line:
                    break
            else:
                raise AssertionError("Первый фрагмент не дошёл до клиента")
        yield
    finally:
        if conn.sock:
            try:
                conn.sock.shutdown(socket.SHUT_RDWR)
            except OSError:
                pass
        if response:
            response.close()
        conn.close()


def await_state(predicate, timeout=2):
    until = time.monotonic() + timeout
    while not predicate():
        check(time.monotonic() < until, "Не подтверждено освобождение места")
        time.sleep(0.02)


def check_queues(base, stats):
    def run(alias="fixture-a", mode="TEXT"):
        return exchange(base, dump(request(mode, model=alias)))

    before = stats()
    with ThreadPoolExecutor(max_workers=3) as pool:
        with held(base), held(base):
            # два активных запроса держат оба места, из трех новых ровно один лишний
            pending = [pool.submit(run) for _ in range(3)]
            complete, queued = wait(pending, timeout=2, return_when=FIRST_COMPLETED)
            check(len(complete) == 1 and len(queued) == 2, "Предел очереди")
            check(complete.pop().result()["status"] == 429, "Нет отказа при перегрузке")
            check(stats()["requests"] == before["requests"] + 2, "Лишняя отправка")
            other = run("fixture-b")
            check(
                correct_text(other, "43") and all(not task.done() for task in queued),
                "Занятый маршрут перекрыл второй",
            )
        for task in queued:
            check(correct_text(task.result(timeout=3), "43"), "Очередь не возобновилась после отмены")
    await_state(lambda: stats()["disconnected"] >= before["disconnected"] + 2)
    check(stats()["requests"] == before["requests"] + 5, "Лишнее обращение при отмене")
    print(
        f"PASS: 2 активных + 2 в очереди, затем 429. Второй маршрут, первый текст {other['first_ms']:.1f} мс"
    )

    before = stats()
    with held(base), held(base), held(base, "fixture-b"):
        check(run("fixture-b")["status"] == 429, "Общий предел")
        with held(base, queued=True):
            time.sleep(0.12)
        time.sleep(0.12)
    await_state(lambda: stats()["disconnected"] >= before["disconnected"] + 3)
    check(
        correct_text(run(), "43") and stats()["requests"] == before["requests"] + 4,
        "Отменённый запрос из очереди попал к модели",
    )

    before = stats()
    check(run(mode="ERR")["status"] == 422, "Код ошибки провайдера")
    check(correct_text(run("fixture-b"), "43"), "Сбой первого маршрута повлиял на второй")
    timeout = run(mode="HANG")
    check(timeout["status"] == 504 and timeout["end_ms"] < 4800, "Срок до заголовков")
    late = run(mode="PREWAIT")
    check(
        late["status"] == 200 and late["failed"] and not late["done"] and late["first_ms"] is not None,
        "Срок после начала потока",
    )
    check(correct_text(run(), "43") and stats()["requests"] == before["requests"] + 5, "Сбой после таймаута")
    print("PASS: общий предел, отмена в очереди, 422, 504, ошибка в потоке и восстановление")


def check_history(base):
    pairs = []
    for n in range(64):
        role = "assistant" if n % 2 else "user"
        pairs.append([role, str(n) + "Я" * 32768])
    digest = hashlib.sha256(dump(pairs)).hexdigest()
    messages = [{"role": role, "content": content} for role, content in pairs]
    messages.append({"role": "user", "content": "AMI_CASE_INTEGRITY " + digest})
    data = dump(request(input=messages))
    result = exchange(base, data)
    check(correct_text(result, "MATCH"), "История изменилась")
    print(f"PASS: совпали роли, порядок и контрольная сумма истории. Размер тела {len(data)} байт")
