from flask import g, current_app
"""
API Routes - JSON API endpoints
"""

from flask import Blueprint, jsonify, request
from backend.library_service import calculate_late_fee_for_book, search_books_in_catalog

api_bp = Blueprint('api', __name__, url_prefix='/api')


@api_bp.get('/billing/members/<patron_id>/returned')
def billing_returned_loans(patron_id):
    """Local demo recovery list; the billing service identifies missing invoices."""
    from contextlib import closing
    from backend.database import get_db_connection
    if not valid_patron(patron_id):
        return jsonify(error='Use a 6-digit member ID.'), 400
    with closing(get_db_connection()) as conn:
        rows = conn.execute('''
            SELECT r.id, r.patron_id, b.title, r.return_date AS returned_date
            FROM borrow_records r JOIN books b ON b.id = r.book_id
            WHERE r.patron_id = ? AND r.return_date IS NOT NULL ORDER BY r.id DESC
        ''', (patron_id,)).fetchall()
    return jsonify([dict(row) for row in rows])


@api_bp.get('/billing/loans/<int:loan_id>')
def billing_loan(loan_id):
    """Local demo integration: calendar dates in the library's Toronto timezone.

    Legacy naive timestamps are interpreted as Toronto wall time.
    Authentication is required before exposing this endpoint publicly.
    """
    from contextlib import closing
    from datetime import datetime
    from zoneinfo import ZoneInfo
    from backend.database import get_db_connection

    def local_date(value):
        parsed = datetime.fromisoformat(value)
        if parsed.tzinfo is not None:
            parsed = parsed.astimezone(ZoneInfo('America/Toronto'))
        return parsed.date().isoformat()

    with closing(get_db_connection()) as conn:
        row = conn.execute(
            'SELECT * FROM borrow_records WHERE id = ?', (loan_id,)
        ).fetchone()
    if row is None:
        return jsonify(error='Loan not found.'), 404
    try:
        return jsonify(id=row['id'], patron_id=row['patron_id'],
                       due_date=local_date(row['due_date']),
                       returned_date=local_date(row['return_date']) if row['return_date'] else None)
    except (ValueError, TypeError):
        return jsonify(error='Invalid stored loan date.'), 500

@api_bp.route('/late_fee/<patron_id>/<int:book_id>')
def get_late_fee(patron_id, book_id):
    """
    Calculate late fee for a specific book borrowed by a patron.
    API endpoint for R4: Late Fee Calculation
    """
    result = calculate_late_fee_for_book(patron_id, book_id)
    return jsonify(result), 501 if 'not implemented' in result.get('status', '') else 200

@api_bp.route('/search')
def search_books_api():
    """
    Search for books via API endpoint.
    Alternative API interface for R5: Book Search Functionality
    """
    search_term = request.args.get('q', '').strip()
    search_type = request.args.get('type', 'title')
    
    if not search_term:
        return jsonify({'error': 'Search term is required'}), 400
    
    # Use business logic function
    books = search_books_in_catalog(search_term, search_type)
    
    return jsonify({
        'search_term': search_term,
        'search_type': search_type,
        'results': books,
        'count': len(books)
    })


from backend.database import get_all_books, get_book_by_id
from backend.library_service import get_patron_active_loans, borrow_book_by_patron, return_book_by_patron


def valid_patron(value):
    return isinstance(value, str) and len(value) == 6 and value.isascii() and value.isdigit()


@api_bp.get('/books')
def books():
    query = request.args.get('q', '').strip()
    field = request.args.get('type', 'title')
    if field not in {'title', 'author', 'isbn'}:
        return jsonify(error='Search type must be title, author or isbn.'), 400
    return jsonify(books=search_books_in_catalog(query, field) if query else get_all_books())


@api_bp.get('/books/<int:book_id>')
def book_detail(book_id):
    book = get_book_by_id(book_id)
    return (jsonify(book=book), 200) if book else (jsonify(error='Book not found.'), 404)


@api_bp.get('/loans/<patron_id>')
def loans(patron_id):
    if not valid_patron(patron_id):
        return jsonify(error='Patron ID must be exactly 6 digits.'), 400
    return jsonify(loans=get_patron_active_loans(patron_id))


@api_bp.post('/loans')
def create_loan():
    return change_loan(borrow_book_by_patron)


@api_bp.post('/returns')
def create_return():
    return change_loan(return_book_by_patron)


def change_loan(action):
    body = request.get_json(silent=True)
    if not isinstance(body, dict):
        return jsonify(error='A JSON object is required.'), 400
    patron_id = g.user['patron_id'] if current_app.config['AUTH_REQUIRED'] else body.get('patron_id')
    book_id = body.get('book_id')
    if not valid_patron(patron_id) or type(book_id) is not int or book_id <= 0:
        return jsonify(error='Provide a 6-digit patron ID and positive integer book ID.'), 400
    if not get_book_by_id(book_id):
        return jsonify(error='Book not found.'), 404
    success, message = action(patron_id, book_id)
    return (jsonify(message=message), 200) if success else (jsonify(error=message), 409)


@api_bp.get('/billing/returned-loans')
def returned_loan_list():
    from contextlib import closing
    from backend.database import get_db_connection
    with closing(get_db_connection()) as conn:
        rows = conn.execute("""SELECT r.id, b.title, r.patron_id
            FROM borrow_records r JOIN books b ON b.id=r.book_id
            WHERE r.return_date IS NOT NULL ORDER BY r.return_date DESC, r.id DESC""").fetchall()
    return jsonify([dict(row) for row in rows])
