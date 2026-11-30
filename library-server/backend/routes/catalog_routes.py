"""
Catalog Routes - Book catalog related endpoints
"""

from flask import Blueprint, render_template, request, redirect, url_for, session
from backend.database import search_books_page

catalog_bp = Blueprint('catalog', __name__)

@catalog_bp.route('/')
def index():
    """Home page redirects to catalog."""
    return redirect(url_for('catalog.catalog'))

@catalog_bp.route('/catalog')
def catalog():
    """
    Display all books in the catalog.
    Implements R2: Book Catalog Display
    """
    query = request.args.get('q', '').strip()
    page = request.args.get('page', 1, type=int)
    books, total, page, pages = search_books_page(query, page)
    return render_template('catalog.html', books=books, query=query, total=total,
                           page=page, pages=pages, patron_id=session.get('patron_id', '654321'))

