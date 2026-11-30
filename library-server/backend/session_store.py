"""Database-backed login sessions; no Flask signing key or secret file."""
import hashlib
import json
import secrets
import sqlite3
import time
from flask.sessions import SessionInterface, SessionMixin
from flask import request


class DatabaseSession(dict, SessionMixin):
    def __init__(self, data=None, token=None):
        super().__init__(data or {})
        self.original = json.dumps(dict(self), sort_keys=True)
        self.token = token
        self.old_token = token

    def clear(self):
        super().clear()
        # Rotate the browser identifier when signing in or out.
        self.token = None


class DatabaseSessionInterface(SessionInterface):
    def token_hash(self, app, token):
        return hashlib.sha256(token.encode()).hexdigest()

    def open_session(self, app, request):
        if request.path == '/health':
            return DatabaseSession()
        token = request.cookies.get(self.get_cookie_name(app))
        if not token or len(token) != 64:
            return DatabaseSession()
        with sqlite3.connect(app.config['DATABASE']) as conn:
            row = conn.execute('SELECT data FROM login_sessions WHERE token_hash=? AND expires_at>?',
                               (self.token_hash(app, token), time.time())).fetchone()
        if row:
            return DatabaseSession(json.loads(row[0]), token)
        return DatabaseSession()

    def save_session(self, app, session, response):
        # Docker probes must not turn into periodic session-table writes.
        if request.path == '/health':
            return
        response.vary.add('Cookie')
        response.headers['Cache-Control'] = 'no-store'
        if session.token and session.original == json.dumps(dict(session), sort_keys=True):
            return
        with sqlite3.connect(app.config['DATABASE']) as conn:
            conn.execute('DELETE FROM login_sessions WHERE expires_at<=?', (time.time(),))
            if session.old_token and session.old_token != session.token:
                conn.execute('DELETE FROM login_sessions WHERE token_hash=?',
                             (self.token_hash(app, session.old_token),))
            if not session:
                if session.token:
                    conn.execute('DELETE FROM login_sessions WHERE token_hash=?',
                                 (self.token_hash(app, session.token),))
                response.delete_cookie(self.get_cookie_name(app), path=self.get_cookie_path(app),
                                       domain=self.get_cookie_domain(app))
                return
            session.token = session.token or secrets.token_hex(32)
            lifetime = int(app.permanent_session_lifetime.total_seconds())
            conn.execute('INSERT OR REPLACE INTO login_sessions(token_hash,data,expires_at) VALUES(?,?,?)',
                         (self.token_hash(app, session.token), json.dumps(dict(session)), time.time()+lifetime))
        response.set_cookie(self.get_cookie_name(app), session.token, max_age=lifetime,
                            httponly=True, samesite='Lax', secure=self.get_cookie_secure(app),
                            path=self.get_cookie_path(app), domain=self.get_cookie_domain(app))
