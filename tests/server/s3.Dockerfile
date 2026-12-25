FROM python:3.12-slim
RUN pip install --no-cache-dir "moto[server,s3]"
EXPOSE 9000
CMD ["moto_server", "-H", "0.0.0.0", "-p", "9000"]
