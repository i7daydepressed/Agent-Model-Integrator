# Agent Model Integrator

Agent Model Integrator (AMI) подключает **GigaChat 4 708B** из Cloud.ru к Codex Desktop и CLI. В экспериментальной версии **v0.0.1** доступна одна текстовая модель. Шлюз и LiteLLM работают в одном контейнере.

> **Только для локальных экспериментов на доверенном компьютере.** В зависимостях есть [известные проблемы безопасности](HOW_IT_WORKS.md#security). Не открывайте порт для сети и не передавайте экспорт контейнера другим людям. В архив `docker export` может попасть ключ Cloud.ru.

## Быстрый старт

Нужны Codex, Docker Compose и [ключ Cloud.ru Foundation Models](https://cloud.ru/docs/foundation-models/ug/topics/guides__api-keys-create) с доступом к `GigaChat/GigaChat-4-708B-A41`. Распакуйте архив вне облачной синхронизации и откройте терминал в папке с [compose.yaml](compose.yaml).

**1. Добавьте ключ.** Если `.env` ещё нет, создайте его из [.env.example](.env.example). На macOS и Linux создать файл можно командой `make init`. Проверьте, что он доступен только вам (`chmod 600 .env` на macOS и Linux). Впишите ключ после `CLOUD_RU_API_KEY=` и сохраните файл.

**2. Запустите шлюз.**

```sh
docker compose up -d --wait
```

**3. Один раз подключите Codex.** Скрипт [сохраняет копию настроек](HOW_IT_WORKS.md#setup) перед дополнением существующего файла.

| Клиент | Что выполнить |
|---|---|
| Desktop на macOS или Linux | `sh connect-codex.sh` |
| CLI на macOS или Linux | `sh connect-codex.sh cli`, затем `codex --profile gigabridge` |
| Windows | [Подключение вручную](HOW_IT_WORKS.md#manual) |

## Первый запрос

При выборе GigaChat Codex может [передать в Cloud.ru](HOW_IT_WORKS.md#privacy) переписку, фрагменты файлов и результаты инструментов. Запросы могут расходовать квоту. Храните ключ и приватный адрес шлюза в секрете.

В **новом чате** выберите **GigaChat 4 708B** с режимом **«Ничего»** (`none`). Попросите ответить одним числом на `17 + 26`. Ожидаемый ответ — `43`.

Если модель не появилась, завершите активные задачи и перезапустите Codex при работающем шлюзе. В старых чатах с вызовами инструментов возможна ошибка HTTP 422.

[Как работает шлюз](HOW_IT_WORKS.md) · [Команды Make и Docker](HOW_IT_WORKS.md#commands) · [Решение проблем](HOW_IT_WORKS.md#troubleshooting) · [Переход к v0.0.1](initial_to_v0.0.1_migration.md)
