"""
Main Flask application entry point for the Library Management System.

This module provides the application factory pattern for creating Flask app instances.
Routes are organized in separate blueprint modules in the routes package.
"""

import os
from pathlib import Path
from flask import Flask
from backend.database import DATABASE, init_database, add_sample_data
from backend.routes import register_blueprints


def create_app(config=None):
    """
    Application factory function to create and configure Flask app.
    
    Returns:
        Flask: Configured Flask application instance
    """
    frontend_root = Path(__file__).resolve().parents[1] / "frontend"
    app = Flask(__name__, template_folder=str(frontend_root / "templates"),
                static_folder=str(frontend_root / "static"), static_url_path="/static")
    app.config.update(DEMO_CLOCK=os.environ.get('LIBRARY_DEMO_CLOCK') == '1',
                      BILLING_BASE_URL=os.environ.get('BILLING_BASE_URL', 'http://127.0.0.1:5051'),
                      DATABASE=os.environ.get("LIBRARY_DATABASE", DATABASE))
    if config:
        app.config.update(config)
    from backend.operations import init_operations
    init_operations(app)
    
    # Initialize the database
    with app.app_context():
        init_database()
    
    # Add sample data for testing and demonstration
    with app.app_context():
        add_sample_data()
        if os.environ.get('LIBRARY_DEMO_CATALOG') == '1' and not app.config.get('TESTING'):
            from backend.demo_catalog import seed_demo_catalog
            seed_demo_catalog()
    
    from backend.auth import init_auth
    init_auth(app)
    from backend.csrf import init_csrf
    init_csrf(app)

    # Register all route blueprints
    register_blueprints(app)
    
    return app


if __name__ == '__main__':
    app = create_app()
    app.run(debug=True, host='0.0.0.0', port=5000)
