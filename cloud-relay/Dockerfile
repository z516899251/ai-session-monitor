FROM node:22-alpine

WORKDIR /app
COPY relay.mjs ./

ENV RELAY_HOST=0.0.0.0 \
    RELAY_PORT=18767 \
    RELAY_DATA_FILE=/data/relay-channels.json \
    RELAY_MIN_LEN=6 \
    RELAY_CAP_MB=4500

VOLUME ["/data"]
EXPOSE 18767

HEALTHCHECK --interval=30s --timeout=5s --start-period=5s --retries=3 \
  CMD wget -qO- http://127.0.0.1:${RELAY_PORT}/api/health >/dev/null 2>&1 || exit 1

CMD ["node", "relay.mjs"]
