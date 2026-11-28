FROM alpine:3.24

RUN apk add --no-cache python3 py3-pillow

WORKDIR /app
COPY mock_camera.py /app/mock_camera.py
RUN chmod 0555 /app/mock_camera.py

ENTRYPOINT ["python3", "/app/mock_camera.py"]
