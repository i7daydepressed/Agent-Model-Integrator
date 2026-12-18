# GNU Make 3.81+ (macOS / Linux). Only Compose reads .env.
.DEFAULT_GOAL := help
SHELL := /bin/sh
PYTHON ?= python3
DIST ?= dist
BRIDGE := docker compose exec -T bridge gigabridge

.PHONY: help init desktop cli up down restart rebuild status logs health config
.PHONY: smoke smoke-tools smoke-search test test-compose test-codex check package

help: ## Показать команды
	@awk 'BEGIN { FS = ":.*## " } /^##@ / { print "\n" substr($$0, 5) } /^[a-z][a-z-]*:.*## / { printf "  make %-14s %s\n", $$1, $$2 }' Makefile

##@ Установка и подключение Codex
init: ## Создать приватный .env из шаблона, сохранив существующий файл
	@set -eu; \
	if [ -L .env ] || { [ -e .env ] && [ ! -f .env ]; }; then \
		printf '%s\n' 'Ожидался обычный файл .env.' >&2; exit 1; \
	elif [ -f .env ]; then \
		printf '%s\n' 'Существующий .env оставлен без изменений.'; \
	else \
		umask 077; set -C; cat .env.example > .env; \
		printf '%s\n' 'Вставьте CLOUD_RU_API_KEY в .env и выполните make desktop или make cli.'; \
	fi

desktop: up ## Запустить шлюз и подключить Codex Desktop
	@sh connect-codex.sh desktop

cli: up ## Запустить шлюз и создать профиль для codex --profile gigabridge
	@sh connect-codex.sh cli

##@ Управление шлюзом
up: ## Запустить в фоне и дождаться готовности
	docker compose up -d --wait

down: ## Остановить шлюз и сохранить том с приватным адресом
	docker compose down

restart: ## Пересоздать контейнер после смены ключа в .env
	docker compose up -d --force-recreate --wait

rebuild: ## Пересобрать образ после изменения кода и запустить шлюз
	docker compose up -d --build --wait

status: ## Показать состояние контейнера
	docker compose ps --all

logs: ## Показать последние 40 строк журнала
	docker compose logs --tail=40 bridge

health: ## Проверить локальный шлюз и адаптер без обращения к модели
	@$(BRIDGE) health

config: ## Вывести приватный блок TOML для ручной настройки Desktop
	@$(BRIDGE) config

##@ Реальные запросы в Cloud.ru расходуют квоту
smoke: ## Проверить текстовый ответ (1 запрос)
	@$(BRIDGE) smoke

smoke-tools: ## Проверить вызов функции и её результат (3 запроса)
	@$(BRIDGE) smoke --tools

smoke-search: ## Проверить поиск инструмента и его вызов (3 запроса)
	@$(BRIDGE) smoke --search

##@ Разработка без ключа Cloud.ru
test: ## Выполнить модульные тесты
	$(PYTHON) -B -m unittest discover -s tests -v

test-compose: ## Проверить установку с временным Docker-проектом и имитацией модели
	$(PYTHON) -B tests/probe_compose.py

test-codex: ## Проверить каталог и поиск инструментов в установленном Codex
	$(PYTHON) -B tests/probe_codex_search.py --legacy
	$(PYTHON) -B tests/probe_codex_picker.py

check: test test-compose ## Запустить модульные тесты и проверку Docker Compose

package: ## Создать папку исходников, ZIP и SHA-256 (по умолчанию в dist/)
	$(PYTHON) -B tools/package.py --output "$(DIST)"
