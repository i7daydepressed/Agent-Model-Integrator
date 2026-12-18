# Agent Model Integrator

**AMI** подключает Codex к **GigaChat 4 708B** через Cloud.ru. Локальная служба на C# принимает запросы Responses, переводит их в Chat Completions и возвращает текст или вызовы инструментов. В экспериментальной **v0.1.0** доступна одна текстовая модель.

> Обновляете работающую **v0.0.1**? Сначала выполните [проверку и перенос](HOW_IT_WORKS.md#upgrade). Для новой установки следуйте инструкции ниже.

## Быстрый старт

Понадобятся Docker с Compose, Codex и [ключ Cloud.ru Foundation Models](https://cloud.ru/docs/foundation-models/ug/topics/guides__api-keys-create) с доступом к `GigaChat/GigaChat-4-708B-A41`. Откройте каталог проекта вне облачной синхронизации. Вариант с Make рассчитан на macOS и Linux с Python 3.11+. Есть [ручная настройка](HOW_IT_WORKS.md#manual) без Python.

1. Выполните `make init`. Откройте созданный `.env` и вставьте ключ после `CLOUD_RU_API_KEY=` одной строкой.
2. Запустите `docker compose up -d --wait`. Команда `make health` проверяет готовность без обращения в облако.
3. Подключите клиент один раз.

| Клиент | Команды |
| --- | --- |
| Codex Desktop | `make desktop`. В новом чате выберите **GigaChat 4 708B**. |
| Codex CLI | `make cli`, затем `codex --profile ami`. |

В новом профиле выбран уровень `none`. Если каталог не обновился, завершите текущие задачи и перезапустите Codex при работающем AMI.

**Первый запрос** — «Ответь только числом. Сколько будет 17 + 26?» Ожидаемый ответ — `43`. Выбранный клиент может передавать в Cloud.ru историю, фрагменты файлов и результаты инструментов. Запросы расходуют квоту. Храните ключ и локальный адрес в секрете.

[Как работает AMI](HOW_IT_WORKS.md) · [Сжатие истории](HOW_IT_WORKS.md#context) · [Безопасность](HOW_IT_WORKS.md#security) · [Команды](HOW_IT_WORKS.md#commands) · [Решение проблем](HOW_IT_WORKS.md#troubleshooting) · [Переход к v0.1.0](AMI_v0.0.1_to_v0.1.0_migration.md)
