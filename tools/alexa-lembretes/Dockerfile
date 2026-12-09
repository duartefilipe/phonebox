FROM python:3.12-alpine

WORKDIR /app
COPY alexa_lembretes.py .

# o script so usa a biblioteca padrao: nada a instalar
ENV PYTHONUNBUFFERED=1 \
    PYTHONIOENCODING=utf-8 \
    ALEXA_LEMBRETES_CONFIG=/config/config.json

VOLUME ["/config"]
CMD ["python", "-u", "alexa_lembretes.py"]
