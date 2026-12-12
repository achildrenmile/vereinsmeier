FROM node:25-alpine@sha256:bdf2cca6fe3dabd014ea60163eca3f0f7015fbd5c7ee1b0e9ccb4ced6eb02ef4 AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci
COPY . .
RUN npm run build

FROM nginxinc/nginx-unprivileged:1.31-alpine@sha256:b5047b9b76845eac124358373c6852377c52e4b05834a47647e955dd91cb8f1e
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
