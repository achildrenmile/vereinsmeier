FROM node:22-alpine AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci
COPY . .
RUN npm run build

FROM nginxinc/nginx-unprivileged:1.31-alpine
# The entrypoint renders templates with envsubst (only variables that are set).
# Output goes to /tmp so the root filesystem can stay read-only.
ENV NGINX_ENVSUBST_OUTPUT_DIR=/tmp \
    CSP_CONNECT=""
USER root
RUN apk upgrade --no-cache \
 && rm -f /etc/nginx/conf.d/default.conf \
 && sed -i 's|include /etc/nginx/conf.d/\*.conf;|include /tmp/*.conf;|' /etc/nginx/nginx.conf \
 && grep -q 'include /tmp/\*.conf;' /etc/nginx/nginx.conf
USER 101
COPY default.conf.template /etc/nginx/templates/default.conf.template
COPY --from=build /app/dist /usr/share/nginx/html
# /usr/share/nginx/html/config.json is replaced per club (ConfigMap mount);
# CSP_CONNECT is the OIDC provider origin, e.g. https://login.example.org.
EXPOSE 8080
