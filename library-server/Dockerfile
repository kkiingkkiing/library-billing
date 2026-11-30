FROM python:3.12-slim
WORKDIR /app
COPY requirements.txt ./
RUN python -m pip install --no-cache-dir --upgrade pip==26.2 \
    && python -m pip install --no-cache-dir -r requirements.txt
COPY app.py ./
COPY backend ./backend
COPY frontend/templates ./frontend/templates
COPY frontend/static ./frontend/static
RUN chmod -R a+rX /app && mkdir /data && useradd --uid 10001 --no-create-home appuser && chown appuser /data
ENV LIBRARY_DATABASE=/data/library.db
USER appuser
EXPOSE 5000
CMD ["gunicorn", "--bind", "0.0.0.0:5000", "--workers", "1", "--threads", "4", "app:create_app()"]
