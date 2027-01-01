# GNU Make 3.81+ для macOS и Linux
.DEFAULT_GOAL := help
SHELL := /bin/sh
PYTHON ?= python3
DIST ?= dist
CLI ?= codex
BUNDLED := /Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex
APP_SERVER ?= $(if $(wildcard $(BUNDLED)),$(BUNDLED),$(CLI))
AMI := docker compose exec -T bridge ami

.PHONY: desktop-build test-desktop test-selection test-mac-upgrade
.PHONY: help init desktop cli up down restart rebuild status logs health config
.PHONY: check-secrets check-settings migrate-settings upgrade-check upgrade rollback smoke smoke-tools smoke-search
.PHONY: test test-unit test-dotnet test-compose test-codex test-upgrade test-ami-upgrade check package
.PHONY: cli-mcp cli-native desktop-mcp desktop-native allow-mcp allow-native search-status search-off

help: ## Показать команды
	@awk 'BEGIN { FS = ":.*## " } /^##@ / { print "\n" substr($$0, 5) } /^[a-z][a-z-]*:.*## / { printf "  make %-16s %s\n", $$1, $$2 }' Makefile

##@ Разработка v0.2.0 · macOS на Apple Silicon
desktop-build: ## Собрать отдельное приложение без установки и без подключения модели
	$(PYTHON) -B tools/build_desktop.py --output "$(DIST)/AMI.app"

test-desktop: ## Проверить окно, службу, профили, ключи и права на изолированном стенде
	$(PYTHON) -Bu tests/check_desktop.py

test-mac-upgrade: ## Проверить смену двух локальных сборок, возврат, права и четыре чата в тестовом каталоге
	$(PYTHON) -Bu tests/check_mac_upgrade.py

test-selection: ## Сверить модель, историю и повторы двух сборок Codex на локальных имитаторах macOS
	@set -eu; stage=$$(mktemp -d); trap 'rm -rf "$$stage"' EXIT; \
		dotnet publish tests/Ami.Tests.csproj -c Release --nologo -o "$$stage"; \
		for probe in catalog selection limits; do \
			$(PYTHON) -Bu "tests/probe_$${probe}_codex.py" "$$stage/Ami.Tests.dll"; \
		done

##@ Установка и подключение Codex
init: ## Создать закрытый .env, сохранив существующий файл
	@set -eu; \
	if [ -L .env ] || { [ -e .env ] && [ ! -f .env ]; }; then \
		printf '%s\n' 'Ожидался обычный файл .env.' >&2; exit 1; \
	elif [ -f .env ]; then \
		printf '%s\n' 'Существующий .env оставлен без изменений.'; \
	else \
		umask 077; set -C; \
		{ cat .env.example; \
		  if [ "$$(uname -s)" = Linux ] && [ "$$(id -u)" != 0 ]; then printf 'AMI_UID=%s\n' "$$(id -u)"; fi; \
		} > .env; \
		printf '%s\n' 'Укажите CLOUD_RU_API_KEY в .env и выполните make desktop или make cli.'; \
	fi

desktop: up ## Добавить провайдера в Codex Desktop
	@$(PYTHON) -B tools/connect_codex.py desktop

cli: up ## Создать профиль для codex --profile ami
	@$(PYTHON) -B tools/connect_codex.py cli

migrate-settings: ## Перенести имена порта и порога в .env без остановки контейнера
	@$(PYTHON) -B tools/upgrade.py migrate-settings

##@ Обновление работающей установки v0.0.1 или v0.1.0
upgrade-check: ## Проверить новую сборку без остановки прежней
	@$(PYTHON) -B tools/upgrade.py check

upgrade: ## Обновить с проверкой адреса и автоматическим возвратом при сбое
	@$(PYTHON) -B tools/upgrade.py upgrade

rollback: ## Вернуть исходный образ последнего обновления (у v0.0.1 есть риск экспорта ключа)
	@$(PYTHON) -B tools/upgrade.py rollback

##@ Веб-поиск в Exa · по умолчанию выключен
cli-mcp: ## Подготовить отдельный профиль codex --profile ami-mcp
	@$(PYTHON) -B tools/connect_codex.py cli-mcp

cli-native: ## Подготовить отдельный профиль codex --profile ami-native
	@$(PYTHON) -B tools/connect_codex.py cli-native

desktop-mcp: ## Подготовить отдельный CODEX_HOME для проверки Desktop с MCP
	@$(PYTHON) -B tools/connect_codex.py desktop-mcp

desktop-native: ## Подготовить отдельный CODEX_HOME для проверки штатного поиска
	@$(PYTHON) -B tools/connect_codex.py desktop-native

allow-mcp: ## Разрешить одну точную строку поиска через MCP на 5 минут
	@$(AMI) search-allow mcp

allow-native: ## Разрешить одну точную строку штатного поиска Codex на 5 минут
	@$(AMI) search-allow native

search-status: ## Проверить состояние разрешения без обращения в Exa
	@$(AMI) search-status

search-off: ## Отозвать разрешение на ещё не отправленную строку
	@$(AMI) search-off

##@ Управление службой
check-settings: ## Проверить .env до пересоздания контейнера
	@$(PYTHON) -B tools/upgrade.py check-settings

up: check-settings ## Запустить и дождаться готовности
	docker compose up -d --wait

down: ## Остановить службу и сохранить том с адресом
	docker compose down

restart: check-settings ## Пересоздать контейнер после смены ключа или порога
	docker compose up -d --force-recreate --wait

rebuild: check-settings ## Пересобрать текущую версию после изменения исходников
	docker compose up -d --build --wait

status: ## Показать состояние
	docker compose ps --all

logs: ## Последние 40 строк
	docker compose logs --tail=40 bridge

health: ## Проверить локальный API без запроса в облако
	@$(AMI) health

config: ## Вывести приватный блок TOML для ручного подключения Desktop
	@$(AMI) config

##@ Реальные запросы в Cloud.ru расходуют квоту
smoke: ## Проверить текстовый ответ (1 запрос)
	@$(AMI) smoke

smoke-tools: ## Проверить текст, вызов функции и возврат результата (3 запроса)
	@$(AMI) smoke --tools

smoke-search: ## Проверить поиск, вызов и возврат результата (3 запроса)
	@$(AMI) smoke --search

##@ Разработка и проверка без ключа Cloud.ru
check-secrets: ## Проверить индекс Git после git add и до коммита
	$(PYTHON) -B -m tools.check_secrets

test: test-unit test-dotnet ## Проверить вспомогательные программы и C#

test-unit: ## Проверить настройку профилей, реле и упаковку
	$(PYTHON) -B -m unittest discover -s tests -v

test-dotnet: ## Выполнить тесты C# в SDK из Dockerfile
	docker build --target checks --progress plain .

test-compose: ## Прогнать протокол, нагрузку, смену ключа и проверку экспорта
	$(PYTHON) -Bu tests/probe_compose.py

test-codex: ## Прогнать стенд с установленными Codex CLI и app-server
	$(PYTHON) -Bu tests/probe_compose.py --codex "$(CLI)" --app-server "$(APP_SERVER)"

test-ami-upgrade: ## Проверить переход с v0.1.0 и возврат к тому же образу
	$(PYTHON) -Bu tests/probe_ami_upgrade.py

test-upgrade: test-ami-upgrade ## Проверить обновление и возврат для v0.1.0 и v0.0.1 из истории Git
	$(PYTHON) -Bu tests/probe_upgrade.py

check: test test-compose ## Выполнить автономные проверки без установленного Codex

package: ## Создать каталог исходников, ZIP и SHA-256
	$(PYTHON) -B tools/package.py --output "$(DIST)"
