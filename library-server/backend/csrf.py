"""Session-bound CSRF protection for browser mutations, including login."""
import hmac
import secrets
from flask import current_app, jsonify, request, session


def init_csrf(app):
    app.config.setdefault('CSRF_ENABLED', True)

    def csrf_token():
        if 'csrf_token' not in session:
            session['csrf_token'] = secrets.token_urlsafe(32)
        return session['csrf_token']

    app.jinja_env.globals['csrf_token'] = csrf_token

    @app.before_request
    def protect_mutation():
        if not current_app.config['CSRF_ENABLED'] or request.method not in ('POST', 'PUT', 'PATCH', 'DELETE'):
            return
        if request.url_rule is None:
            return
        expected = session.get('csrf_token', '')
        supplied = request.headers.get('X-CSRF-Token', '') or request.form.get('csrf_token', '')
        if not expected or not supplied or not hmac.compare_digest(expected.encode(), supplied.encode()):
            return jsonify(error='Refresh the page and submit again (CSRF token required).'), 403
