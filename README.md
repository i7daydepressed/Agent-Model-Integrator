# Agent Model Integrator

**AMI** подключает Codex к **GigaChat 4 708B** через Cloud.ru. Локальная служба на C# принимает запросы Responses, переводит их в Chat Completions и возвращает текст или вызовы инструментов.

**В разработке · v0.2.0** — [фоновый запуск на macOS без Docker, окно ключей и выбор моделей Cloud.ru и Sber AI Studio прямо в чате](AMI_v0.1.5_to_v0.2.0_migration.md). Для Mac есть [отдельный прототип 022](AMI_v0.2.0_research.md#choices) с имитаторами. Инструкция ниже относится к действующему шлюзу v0.1.5 в Docker.

**[Экспериментальный выпуск v0.1.5](https://github.com/i7daydepressed/Agent-Model-Integrator/releases/tag/v0.1.5)** · [Скачать ZIP](https://github.com/i7daydepressed/Agent-Model-Integrator/releases/download/v0.1.5/AgentModelIntegrator.zip) · [SHA-256](https://github.com/i7daydepressed/Agent-Model-Integrator/releases/download/v0.1.5/AgentModelIntegrator.zip.sha256)

AMI запускается на вашем компьютере в Docker с Azure Linux. Запросы к модели уходят в Cloud.ru. [Что изолирует Docker](HOW_IT_WORKS.md#container) · [Почему Azure Linux](docs/v0.1.5/AMI_v0.1.5_research.md#azure-decision) · [Какие предупреждения о библиотеках остаются открытыми](docs/v0.1.5/AMI_v0.1.5_research.md#candidate-verification)

> **Ограничения.** Оба способа поиска проверены на стенде. В окне Desktop ещё нужно подтвердить вызов каждого из них и показ источников. При одновременном старте запросов в двух чатах Cloud.ru может [вернуть 429](docs/v0.1.5/AMI_v0.1.5_research.md#parallel-requests).

> Если v0.1.0 или v0.0.1 уже работает, начните с [обновления с возможностью возврата](HOW_IT_WORKS.md#upgrade). Для первой установки используйте быстрый старт.

## Быстрый старт

Понадобятся Docker с Compose, Codex и [ключ Cloud.ru Foundation Models](https://cloud.ru/docs/foundation-models/ug/topics/guides__api-keys-create) с доступом к `GigaChat/GigaChat-4-708B-A41`. Откройте каталог проекта вне облачной синхронизации. Вариант с Make рассчитан на macOS и Linux с Python 3.11+. Есть [ручная настройка](HOW_IT_WORKS.md#manual) без Python.

1. Выполните `make init`. Откройте созданный `.env` и вставьте ключ после `CLOUD_RU_API_KEY=` одной строкой.
2. Запустите `docker compose up -d --wait`. Команда `make health` проверяет готовность без обращения в облако.
3. Подключите клиент один раз.

| Клиент | Команды |
| --- | --- |
| Codex Desktop | `make desktop`. В новом чате выберите **GigaChat 4 708B**. |
| Codex CLI | `make cli`, затем `codex --profile ami`. |

В новом профиле выбран уровень `none`. Если каталог не обновился, завершите текущие задачи и перезапустите Codex при работающем AMI. В заполненном файле настроек Desktop сохраняется прежний выбор. Для CLI при конфликте настроек профиля `ami` установщик остановится. [Как задать GigaChat по умолчанию](HOW_IT_WORKS.md#provider-selection).

**Первый запрос** — «Ответь только числом. Сколько будет 17 + 26?» Ожидаемый ответ — `43`. При выборе GigaChat клиент может передавать через AMI в Cloud.ru историю, фрагменты файлов и результаты инструментов. Запросы расходуют квоту. Храните ключ и локальный адрес в секрете.

**Сообщение из другого чата** AMI передаёт как цитату. Модель может ответить на вопрос из цитаты. Инструменты на этом ходу заблокированы. После [сжатия истории](docs/v0.1.5/AMI_v0.1.5_research.md#quote-origin) указание на источник может пропасть. Для действий с данными проверьте [разрешения инструментов в Codex](HOW_IT_WORKS.md#external-message).

**Веб-поиск** по умолчанию выключен. В CLI можно выбрать [MCP или штатный поиск Codex](HOW_IT_WORKS.md#web-search). Для проверки в Desktop предусмотрены [отдельные тестовые профили](HOW_IT_WORKS.md#search-desktop). Оба способа передают в Exa только разрешённую строку и служебные параметры. Результат попадает в историю, которую Codex отправляет модели.

## Почему порог сжатия — 258 000 токенов

По каталогу AMI Codex рассчитывает окно **950 000** токенов. Фактический предел API мы не установили. По умолчанию AMI задаёт порог сводки **258 000**. Так мы сохранили поведение v0.0.1 и оставили запас для крупных результатов инструментов. Для сравнения, при пороге 900 000 до границы окна остаётся всего 50 000 токенов. После сводки в следующие запросы обычно входит меньше истории. У более раннего сжатия есть цена — дополнительный вызов модели и риск потерять детали.

В [трёх синтетических историях](docs/v0.1.5/AMI_v0.1.5_research.md#context) при расчётных 900 000 токенов API сообщил около 523 000, и во всех трёх ответах исчезли четыре ранних значения. Поэтому в v0.1.5 сохраняем **258 000** по умолчанию. Параметр `AMI_COMPACTION_MODE=auto` в `.env` передаёт выбор клиенту. На проверенной сборке Codex он выбрал 900 000. Оптимум для всех задач пока неизвестен. [Как это работает и как применить настройку](HOW_IT_WORKS.md#context).

[Как работает AMI](HOW_IT_WORKS.md) · [Все возможности](HOW_IT_WORKS.md#areas) · [Карта классов](HOW_IT_WORKS.md#architecture) · [Сжатие истории](HOW_IT_WORKS.md#context) · [Безопасность](HOW_IT_WORKS.md#security) · [Обновления контейнера](docs/v0.1.5/AMI_v0.1.5_research.md#azure-maintenance) · [Команды](HOW_IT_WORKS.md#commands) · [Решение проблем](HOW_IT_WORKS.md#troubleshooting) · [Переход к v0.1.0](docs/v0.1.0/AMI_v0.0.1_to_v0.1.0_migration.md)

**v0.1.5** · [Что изменилось с v0.1.0](docs/v0.1.5/AMI_v0.1.0_to_v0.1.5_migration.md) · [Исследования](docs/v0.1.5/AMI_v0.1.5_research.md)

**Проект v0.2.0** · [Что изменится](AMI_v0.1.5_to_v0.2.0_migration.md) · [ТЗ](AMI_v0.2.0_TZ.md) · [Пакетный план](AMI_v0.2.0_package_plan.md) · [Исследования](AMI_v0.2.0_research.md)
