"""Internal read-only API with a worker pool independent of the billing bridge."""
import hmac
import os
import sqlite3
from flask import Flask, jsonify, request
from backend.database import DATABASE
from backend.routes.api_routes import (
    billing_loan, billing_returned_loans, returned_loan_list,
)


def create_billing_reader(config=None):
    app = Flask(__name__, static_folder=None)
    # The reader holds only the credential billing uses to read loans, never the billing API credential.
    app.config.update(DATABASE=os.environ.get('LIBRARY_DATABASE', DATABASE),
                      LIBRARY_READ_TOKEN=os.environ.get('LibraryReadToken') or os.environ.get('BillingServiceToken', ''))
    config = dict(config or {})
    if 'BILLING_SERVICE_TOKEN' in config:  # legacy shared credential
        config.setdefault('LIBRARY_READ_TOKEN', config['BILLING_SERVICE_TOKEN'])
    app.config.update(config)
    app.config['DATABASE_READ_ONLY'] = True
    if not app.config['LIBRARY_READ_TOKEN']:
        raise RuntimeError('LibraryReadToken (or legacy BillingServiceToken) is required for the internal reader.')
    from backend.operations import init_operations
    init_operations(app)

    # Do not initialize schema, seed data, register UI/bridge routes, or save sessions.
    @app.before_request
    def authorize_service():
        if request.path == '/health':
            return
        supplied = request.headers.get('X-Service-Token', '')
        expected = app.config['LIBRARY_READ_TOKEN']
        if not hmac.compare_digest(supplied.encode(), expected.encode()):
            return jsonify(error='Service credential required.'), 401

    @app.errorhandler(sqlite3.OperationalError)
    def database_unavailable(error):
        app.logger.warning('Library reader database unavailable: %s', error)
        return jsonify(error='Library data unavailable.'), 503

    app.add_url_rule('/api/billing/loans/<int:loan_id>', view_func=billing_loan, methods=['GET'])
    app.add_url_rule('/api/billing/members/<patron_id>/returned',
                     view_func=billing_returned_loans, methods=['GET'])
    app.add_url_rule('/api/billing/returned-loans', view_func=returned_loan_list, methods=['GET'])
    return app
