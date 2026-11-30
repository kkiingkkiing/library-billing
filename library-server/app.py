"""Compatibility entry point: flask --app app and gunicorn app:create_app."""
from backend.app import create_app

if __name__ == '__main__':
    create_app().run(host='127.0.0.1', port=5000)
