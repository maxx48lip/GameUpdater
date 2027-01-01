#!/usr/bin/env bash
# =============================================================================
# simple-export.sh — только заливка сборки игры через Exporter (без VPS-настройки,
# без сборки лаунчера и без веб-ассетов из deploy.sh)
#
# Запуск:
#   ./simple-export.sh [version] [-- <доп. аргументы экспортера>]
#     - version по умолчанию 1.0.0 (можно опустить — экспортер спросит интерактивно)
#     - доп. аргументы передаются в Exporter, например:
#       ./simple-export.sh 1.2.3 -- --path /path/to/build --dry-run
#
# Настройки берутся из .env (шаблон — example.env); при отсутствии файла их можно
# передать env-переменными: VPS_HOST=... ./simple-export.sh [version]
# SFTP — по ключу: путь к приватному ключу задаётся в exporter.json ("sftpKeyPath").
# exporter.json — скопируйте из exporter.example.json и заполните своими значениями.
# =============================================================================
set -euo pipefail
cd "$(dirname "$0")"

# Очистка консоли при прямом запуске; deploy.sh ставит SIMPLE_EXPORT_NO_CLEAR=1.
if [ -z "${SIMPLE_EXPORT_NO_CLEAR:-}" ] && [ -t 1 ]; then clear; fi

if [ -f .env ]; then
    set -a
    # shellcheck disable=SC1091
    . ./.env
    set +a
fi

[ -f exporter.json ] || { echo "exporter.json not found — copy exporter.example.json to exporter.json and fill in your values." >&2; exit 1; }

VERSION=${1:-}
shift || true   # если version не передан, оставшиеся аргументы идут в Exporter как есть

# Если первый аргумент — флаг (начинается с "-"), это не версия: всё уходит в Exporter.
if [ -n "$VERSION" ] && [ "${VERSION:0:1}" = "-" ]; then EXTRA=("$VERSION" "$@"); VERSION=""; else EXTRA=("$@"); fi

# Убираем разделитель "--" (если он был) — парсер экспортера его не понимает.
if [ "${#EXTRA[@]}" -gt 0 ] && [ "${EXTRA[0]}" = "--" ]; then EXTRA=("${EXTRA[@]:1}"); fi

ARGS=(--config exporter.json)
[ -n "$VERSION" ] && ARGS+=(--version "$VERSION")

echo "== Uploading game build ${VERSION:-(interactive)} (Exporter)"
dotnet run --project ../GameUpdater/src/GameUpdater.Exporter -c Release \
    -- "${ARGS[@]}" ${EXTRA[@]+"${EXTRA[@]}"}
