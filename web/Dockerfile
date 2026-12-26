FROM node:22-alpine AS build
WORKDIR /web
COPY web/package*.json ./
RUN npm ci
COPY web/ ./
COPY Version.props /Version.props
ARG FLEXGET_APP_VERSION
ARG FLEXGET_BUILD_COMMIT
ARG FLEXGET_BUILD_BRANCH
ARG FLEXGET_BUILD_DATE
RUN npm run build

FROM nginx:1.27-alpine
RUN apk add --no-cache openssl
COPY web/nginx.conf /etc/flexget/nginx.conf.template
COPY web/40-flexget-config.sh /docker-entrypoint.d/40-flexget-config.sh
RUN sed -i 's/\r$//' /docker-entrypoint.d/40-flexget-config.sh && chmod +x /docker-entrypoint.d/40-flexget-config.sh
COPY --from=build /web/dist /usr/share/nginx/html
EXPOSE 80 443
