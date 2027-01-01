#!/usr/bin/env bash
# =============================================================================
# setup-simple.sh — простая настройка VPS для GameUpdater (Debian 12 / Ubuntu 22+)
#
# В отличие от setup-vps.sh:
#   - SSH/SFTP только по ключу: PasswordAuthentication no, PermitRootLogin
#     prohibit-password; публичный ключ деплоя должен быть в authorized_keys ДО запуска.
#   - Nginx работает напрямую на хосте (не в Docker), отдаёт /srv/gamefiles/www;
#   - HTTPS через Let's Encrypt для $DOMAIN (webroot-режим, как в setup-vps.sh).
#
# Запуск (на VPS, от root):
#   DOMAIN=files.example.com EMAIL=admin@example.com ./setup-simple.sh
#   NO_SSL=1 DOMAIN=files.example.com ./setup-simple.sh    # только plain HTTP
#
# Идемпотентен: повторный запуск безопасен.
# =============================================================================
set -euo pipefail

DOMAIN="${DOMAIN:?Set the DOMAIN env var, e.g. DOMAIN=files.example.com}"
EMAIL="${EMAIL:-}"
NO_SSL="${NO_SSL:-0}"
WEB_ROOT=/srv/gamefiles/www
ACME_WEBROOT=/var/www/letsencrypt
NGINX_SITE="/etc/nginx/sites-available/$DOMAIN.conf"

if [ "$(id -u)" -ne 0 ]; then
    echo "Run as root." >&2
    exit 1
fi

# EMAIL опционален: без него регистрация Let's Encrypt идёт без контактного адреса
# (автопродление при этом работает). Добавить позже: certbot reconfigure -d $DOMAIN --email <addr>

log() { printf '\n\033[1;34m== %s ==\033[0m\n' "$*"; }

# --- 1. Пакеты -----------------------------------------------------------------
log "Packages"
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -y -qq nginx openssh-server >/dev/null
if [ "$NO_SSL" != "1" ]; then
    apt-get install -y -qq certbot >/dev/null
fi

# Swap как страховка от OOM на малом VPS (только если его нет)
if ! swapon --show | grep -q .; then
    log "Swap 1GB"
    fallocate -l 1G /swapfile
    chmod 600 /swapfile
    mkswap /swapfile >/dev/null
    swapon /swapfile
    grep -q '/swapfile' /etc/fstab || echo '/swapfile none swap sw 0 0' >> /etc/fstab
fi

# --- 2. Каталоги -----------------------------------------------------------------
log "Directories"
mkdir -p "$WEB_ROOT" "$ACME_WEBROOT"

# --- 3. Nginx --------------------------------------------------------------------
# HTTP-only сайт: ACME-челленджи + (редирект на HTTPS | отдача статики при NO_SSL=1).
write_http_site() {
    if [ "$NO_SSL" = "1" ]; then
        cat > "$NGINX_SITE" <<'EOF'
server {
    listen 80 default_server;
    listen [::]:80 default_server;
    server_name __DOMAIN__;

    # Рейт-лимиты от флуда (зоны — в conf.d/rathole-monitoring.conf)
    limit_req zone=req_limit burst=50 nodelay;
    limit_conn conn_limit 32;

    root /srv/gamefiles/www;
    index index.html;

    location ^~ /.well-known/acme-challenge/ {
        root /var/www/letsencrypt;
    }

    location / {
        try_files $uri $uri/ =404;
    }
}
EOF
    else
        cat > "$NGINX_SITE" <<'EOF'
server {
    listen 80 default_server;
    listen [::]:80 default_server;
    server_name __DOMAIN__;

    # Рейт-лимиты от флуда (зоны — в conf.d/rathole-monitoring.conf)
    limit_req zone=req_limit burst=50 nodelay;
    limit_conn conn_limit 32;

    location ^~ /.well-known/acme-challenge/ {
        root /var/www/letsencrypt;
    }

    location / {
        return 301 https://$host$request_uri;
    }
}
EOF
    fi
    sed -i "s/__DOMAIN__/$DOMAIN/" "$NGINX_SITE"
}

# Финальный сайт: HTTP (ACME + редирект) и HTTPS со статикой.
write_https_site() {
    cat > "$NGINX_SITE" <<EOF
# --- HTTP: ACME-челленджи Let's Encrypt + редирект на HTTPS -------------------
server {
    listen 80 default_server;
    listen [::]:80 default_server;
    server_name $DOMAIN;

    location ^~ /.well-known/acme-challenge/ {
        root $ACME_WEBROOT;
    }

    location / {
        return 301 https://\$host\$request_uri;
    }
}

# --- HTTPS: статика для автообновления игры + страница скачивания лаунчера ----
server {
    listen 443 ssl http2;
    listen [::]:443 ssl http2;
    server_name $DOMAIN;

    root $WEB_ROOT;
    index index.html;

    ssl_certificate     /etc/letsencrypt/live/$DOMAIN/fullchain.pem;
    ssl_certificate_key /etc/letsencrypt/live/$DOMAIN/privkey.pem;
    ssl_protocols TLSv1.2 TLSv1.3;
    ssl_session_cache shared:SSL:10m;
    ssl_session_timeout 1d;

    # --- Защита от сканеров и флуда ---------------------------------------------
    # Рейт-лимиты (зоны — в conf.d/rathole-monitoring.conf): страховка от флудов,
    # которые могут триггерить анти-DDoS провайдера. Лимиты с запасом для легитимного
    # использования: загрузчик игры делает несколько запросов при старте (покрывает burst),
    # музыкальные клиенты — редкие API-вызовы + длинные стрим-соединения (1 соединение = 1 запрос).
    limit_req zone=req_limit burst=50 nodelay;
    limit_conn conn_limit 32;

    # --- Эксплойт-пути, которых на сервере нет: закрываем соединение без ответа --
    # Наблюдаемая атака: ASP.NET RCE "NEMESIIS" (path traversal через default.aspx) +
    # типовые сканерские пути (WordPress, phpMyAdmin). 444 = close без ответа.
    # Lookahead исключает наши приложения, чтобы не блокировать файлы с похожими именами
    # в File Browser/Navidrome (/filebrowser/api/raw/<имя>).
    location ~* ^/(?!navidrome|filebrowser|monitoring|files|api).*\.(aspx|asp)(?:$|[/?]) { return 444; }
    location ~* ^/(?!navidrome|filebrowser|monitoring|files|api)(wp-|phpmyadmin|cgi-bin) { return 444; }
    location = /.env { return 444; }

    # --- Производительность (малый VPS) ----------------------------------------
    sendfile on;
    tcp_nopush on;
    # Короткое valid-окно намеренно: после деплоя файл из files/* может отдаваться
    # по старому fd до open_file_cache_valid. Launcher сверяет MD5 и повторяет
    # скачивание (до 3 раз), поэтому окно перекрывается ретраями.
    open_file_cache max=2048 inactive=30s;
    open_file_cache_valid 5s;
    open_file_cache_min_uses 1;
    open_file_cache_errors on;

    # --- Сжатие: только текстовые типы (.zip/.pak уже сжаты) --------------------
    gzip on;
    gzip_vary on;
    gzip_comp_level 5;
    gzip_min_length 1024;
    gzip_types application/json text/plain text/css application/javascript image/svg+xml;

    # --- Кэширование метаданных: всегда сверять с сервером ----------------------
    location = /version.json {
        add_header Cache-Control "no-cache";
    }

    location = /manifest.json {
        add_header Cache-Control "no-cache";
    }

    # --- Игровые файлы: кэш навсегда (целостность — по MD5 из манифеста) --------
    location /files/ {
        add_header Cache-Control "public, max-age=31536000, immutable";
    }

    # --- Мониторинг Beszel через rathole-туннель (loopback :8091) --------------
    # Rathole-сервер на этом VPS публикует beszel с локального сервера за NAT на
    # 127.0.0.1:8091 (установка — ml_services/deploy-rathole.sh). Префикс срезается,
    # как в nginx контейнера ml_services; upgrade-заголовки — из conf.d/rathole-monitoring.conf.
    location = /monitoring { return 301 /monitoring/; }

    location /monitoring/ {
        proxy_pass http://127.0.0.1:8091/;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        proxy_http_version 1.1;
        proxy_set_header Upgrade \$http_upgrade;
        proxy_set_header Connection \$connection_upgrade;
    }

    # --- Navidrome через rathole-туннель (loopback :8092) ----------------------
    # В отличие от /monitoring/ префикс НЕ срезается: ND_BASEURL=/navidrome/, приложение
    # само обслуживает подпуть. proxy_pass без URI передаёт исходный путь как есть.
    location = /navidrome { return 301 /navidrome/; }

    location /navidrome/ {
        proxy_pass http://127.0.0.1:8092;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        proxy_http_version 1.1;
        proxy_set_header Upgrade \$http_upgrade;
        proxy_set_header Connection \$connection_upgrade;
        proxy_buffering off;   # стриминг аудио — без буферизации на диске VPS
    }

    # --- File Browser через rathole-туннель (loopback :8093) -------------------
    # Префикс НЕ срезается: filebrowser работает с baseURL=/filebrowser (settings.json),
    # приложение само обслуживает подпуть. client_max_body_size 0 — без лимита на загрузку
    # музыкальных файлов. ВНИМАНИЕ: /files/ занят игровым сайтом, поэтому путь другой.
    location = /filebrowser { return 301 /filebrowser/; }

    location /filebrowser/ {
        proxy_pass http://127.0.0.1:8093;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-IP \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        proxy_http_version 1.1;
        proxy_set_header Upgrade \$http_upgrade;
        proxy_set_header Connection \$connection_upgrade;
        client_max_body_size 0;   # загрузка файлов любого размера (музыка)
        proxy_buffering off;      # стриминг скачиваний — без буферизации на диске VPS
    }

    # --- Игровой API ml_services через rathole-туннель (loopback :8094) --------
    # Гейтвей на локальном сервере за NAT (:9001, docker-compose.prod.yml) публикуется
    # rathole на 127.0.0.1:8094 (установка — ml_services/deploy-rathole.sh). Префикс /api
    # срезается: клиент ходит в https://$DOMAIN/api/auth/..., гейтвей видит /auth/...
    # как при прямом подключении. X-Real-Ip/X-Forwarded-For — реальный IP игрока для
    # журнала входов (см. clientIP в auth-service).
    location = /api { return 301 /api/; }

    # Swagger гейтвея наружу закрыт: loopback-guard в коде не срабатывает через цепочку
    # rathole → LAN-nginx (последний хоп до гейтвея — docker-мост, не loopback), поэтому
    # блокируем на краю. Длинный префикс имеет приоритет над /api/.
    location /api/swagger { return 403; }

    location /api/ {
        proxy_pass http://127.0.0.1:8094/;
        proxy_set_header Host \$host;
        proxy_set_header X-Real-Ip \$remote_addr;
        proxy_set_header X-Forwarded-For \$proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto https;
        proxy_http_version 1.1;
        proxy_set_header Upgrade \$http_upgrade;
        proxy_set_header Connection \$connection_upgrade;
    }

    # --- Остальное (index.html, zip лаунчера): ревалидация при каждом запросе ---
    location / {
        add_header Cache-Control "no-cache";
    }
}
EOF
}

nginx_ctl() { nginx -t && (systemctl reload nginx 2>/dev/null || systemctl restart nginx); }

log "Nginx site"
ln -sf "$NGINX_SITE" "/etc/nginx/sites-enabled/$(basename "$NGINX_SITE")"
rm -f /etc/nginx/sites-enabled/default   # не отдавать дефолтную страницу на :80

# Upgrade-заголовки для location /monitoring/ (Beszel через rathole) + зоны рейт-лимита.
# map и limit_*_zone могут жить только в http-контексте, а sites-available — server-контекст,
# поэтому отдельный файл.
cat > /etc/nginx/conf.d/rathole-monitoring.conf <<'EOF_MAP'
map $http_upgrade $connection_upgrade {
    default upgrade;
    ''      close;
}

# --- Рейт-лимиты (http-контекст) --------------------------------------------------
# Зоны на IP клиента: устройства за одним NAT делят счётчик, поэтому лимиты с большим
# запасом для легитимного использования (загрузчик игры, музыкальные клиенты). Это
# страховка от флудов, которые могут триггерить анти-DDoS провайдера VPS.
limit_req_zone $binary_remote_addr zone=req_limit:10m rate=10r/s;
limit_conn_zone $binary_remote_addr zone=conn_limit:10m;
EOF_MAP

if [ "$NO_SSL" = "1" ]; then
    write_http_site
else
    if [ -f "/etc/letsencrypt/live/$DOMAIN/fullchain.pem" ]; then
        log "Certificate exists — final config"
        write_https_site
    else
        log "Issuing Let's Encrypt certificate (webroot)"
        # Временный HTTP-конфиг: челленджи /.well-known/acme-challenge/ отдаёт сам nginx.
        write_http_site
        nginx_ctl
        if [ -n "$EMAIL" ]; then
            EMAIL_ARGS=(--email "$EMAIL")
        else
            EMAIL_ARGS=(--register-unsafely-without-email)
        fi
        certbot certonly --webroot -w "$ACME_WEBROOT" -d "$DOMAIN" \
            "${EMAIL_ARGS[@]}" --agree-tos --no-eff-email --non-interactive
        # Автопродление: после renew перезагружаем nginx.
        mkdir -p /etc/letsencrypt/renewal-hooks/deploy
        printf '#!/bin/sh\nsystemctl reload nginx 2>/dev/null || systemctl restart nginx\n' \
            > "/etc/letsencrypt/renewal-hooks/deploy/reload-$DOMAIN.sh"
        chmod +x "/etc/letsencrypt/renewal-hooks/deploy/reload-$DOMAIN.sh"
        write_https_site
    fi
fi

nginx_ctl

# --- 4. SSH/SFTP -------------------------------------------------------------------
log "SSH/SFTP"
SSHD=/etc/ssh/sshd_config
sed -ri 's/^#?PasswordAuthentication.*/PasswordAuthentication no/' "$SSHD"
sed -ri 's/^#?PermitRootLogin.*/PermitRootLogin prohibit-password/' "$SSHD"
grep -Eq '^Subsystem[[:space:]]+sftp' "$SSHD" || echo 'Subsystem sftp internal-sftp' >> "$SSHD"
sshd -t && (systemctl reload ssh 2>/dev/null || systemctl restart ssh)

# --- 5. Firewall ---------------------------------------------------------------------
log "Firewall"
if command -v ufw >/dev/null 2>&1 && ufw status 2>/dev/null | grep -q 'Status: active'; then
    ufw allow OpenSSH >/dev/null
    ufw allow 80/tcp >/dev/null
    if [ "$NO_SSL" != "1" ]; then
        ufw allow 443/tcp >/dev/null
    fi
fi

# --- Готово ---------------------------------------------------------------------------
log "Done"
echo "Web root : $WEB_ROOT"
if [ "$NO_SSL" = "1" ]; then
    echo "Served at: http://$DOMAIN/ (plain HTTP)"
else
    echo "Served at: https://$DOMAIN/"
    # Автопродление: certbot.timer запускает "certbot renew" 2 раза в сутки;
    # при продлении срабатывает renewal-hook, перезагружающий nginx.
    systemctl is-active certbot.timer >/dev/null 2>&1 || systemctl enable --now certbot.timer
    echo "Auto-renew: $(systemctl list-timers certbot.timer --no-pager --no-legend | head -1)"
fi
echo "SFTP     : root@<ip> — только по ключу (authorized_keys)"
