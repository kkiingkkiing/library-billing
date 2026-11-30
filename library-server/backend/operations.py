"""Request correlation and local database health; no dependency callbacks."""
import json
import logging
import re
import sqlite3
import time
import uuid
from pathlib import Path
from flask import g, jsonify, request
from backend.database import get_db_connection


def init_operations(app):
    app.logger.setLevel(logging.INFO)

    @app.before_request
    def start_request():
        supplied = request.headers.get('X-Request-ID', '')
        g.request_id = supplied if re.fullmatch(r'[A-Za-z0-9_-]{1,64}', supplied) else uuid.uuid4().hex
        g.request_started = time.monotonic()

    @app.after_request
    def finish_request(response):
        response.headers['X-Request-ID'] = g.request_id
        if request.path != '/health' or response.status_code >= 500:
            app.logger.log(logging.ERROR if response.status_code >= 500 else logging.INFO,
                           json.dumps(dict(event='request', request_id=g.request_id,
                                           method=request.method,
                                           route=str(request.url_rule) if request.url_rule else 'unmatched',
                                           status=response.status_code,
                                           duration_ms=round((time.monotonic()-g.request_started)*1000, 2))))
        return response

    @app.get('/health')
    def health():
        try:
            # Health must not create an empty DB if the original file is missing.
            conn = sqlite3.connect(Path(app.config['DATABASE']).resolve().as_uri() + '?mode=ro',
                                   uri=True, timeout=2)
            try:
                conn.execute('SELECT id FROM books LIMIT 1').fetchone()
            finally:
                conn.close()
            return jsonify(status='ok')
        except sqlite3.Error:
            return jsonify(status='unavailable'), 503
