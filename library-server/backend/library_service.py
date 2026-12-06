"""
Library Service Module - Business Logic Functions
Contains all the core business logic for the Library Management System
"""

from datetime import datetime, timedelta
from typing import Dict, List, Tuple
from backend.library_clock import library_now
from backend.database import get_db_connection
from contextlib import closing


def _row_to_dict(row):
    return dict(row)


def _acquire_conn():
    return get_db_connection()


def borrow_book_by_patron(patron_id: str, book_id: int) -> Tuple[bool, str]:
    """Check limits and update loan/inventory in one serialized transaction."""
    if not isinstance(patron_id, str) or len(patron_id) != 6 or not patron_id.isascii() or not patron_id.isdigit():
        return False, "Invalid patron ID. Must be exactly 6 digits."
    with closing(_acquire_conn()) as conn, conn:
        conn.execute("BEGIN IMMEDIATE")
        return borrow_in_transaction(conn, patron_id, book_id, library_now())


def borrow_in_transaction(conn, patron_id, book_id, now):
    book = conn.execute("SELECT * FROM books WHERE id = ?", (book_id,)).fetchone()
    if not book:
        return False, "Book not found."
    if book['available_copies'] <= 0:
        return False, "This book is currently not available."
    count = conn.execute("SELECT COUNT(*) FROM borrow_records WHERE patron_id = ? AND return_date IS NULL", (patron_id,)).fetchone()[0]
    if count >= 5:
        return False, "You have reached the maximum borrowing limit of 5 books."
    if conn.execute("SELECT 1 FROM borrow_records WHERE patron_id = ? AND book_id = ? AND return_date IS NULL", (patron_id, book_id)).fetchone():
        return False, "You already have an active loan for this book."
    due = now + timedelta(days=14)
    conn.execute("INSERT INTO borrow_records (patron_id, book_id, borrow_date, due_date) VALUES (?, ?, ?, ?)", (patron_id, book_id, now.isoformat(), due.isoformat()))
    conn.execute("UPDATE books SET available_copies = available_copies - 1 WHERE id = ?", (book_id,))
    return True, f'Successfully borrowed "{book["title"]}". Due date: {due:%Y-%m-%d}.'


def return_book_by_patron(patron_id: str, book_id: int, *, returned_at=None, expected_id=None) -> Tuple[bool, str]:
    """Return one active loan and restore inventory atomically."""
    if not isinstance(patron_id, str) or len(patron_id) != 6 or not patron_id.isascii() or not patron_id.isdigit():
        return False, "Invalid patron ID. Must be exactly 6 digits."
    with closing(_acquire_conn()) as conn, conn:
        conn.execute("BEGIN IMMEDIATE")
        record = conn.execute("SELECT id, borrow_date FROM borrow_records WHERE patron_id = ? AND book_id = ? AND return_date IS NULL ORDER BY id LIMIT 1", (patron_id, book_id)).fetchone()
        if not record:
            return False, "No active borrow record for this patron and book."
        if expected_id is not None and record['id'] != expected_id:
            return False, "This sample loan has already been returned."
        now = returned_at or library_now()
        if now.date() < datetime.fromisoformat(record['borrow_date']).date():
            return False, "Return date cannot be before the borrowing date."
        conn.execute("UPDATE borrow_records SET return_date = ? WHERE id = ?", (now.isoformat(), record['id']))
        conn.execute("UPDATE books SET available_copies = MIN(available_copies + 1, total_copies) WHERE id = ?", (book_id,))
    return True, "Book returned successfully."

def search_books_in_catalog(search_term: str, search_type: str) -> List[Dict]:
    """
    Search for books in the catalog (R2).
    - search_type in {"title", "author", "isbn"}; defaults to "title" if invalid
    - partial match, case-insensitive
    - returns list of dicts ordered by title ASC, id ASC
    """
    if search_term is None:
        return []
    q = str(search_term).strip()
    if q == "":
        return []
    field = (search_type or "title").lower()
    if field not in {"title", "author", "isbn"}:
        field = "title"
    
    conn = _acquire_conn(); cur = conn.cursor()
    like_param = f"%{q.lower()}%"
    cur.execute(
        f"""
        SELECT id, title, author, isbn, total_copies, available_copies
        FROM books
        WHERE lower({field}) LIKE ?
        ORDER BY title ASC, id ASC
        """,
        (like_param,),
    )
    rows = cur.fetchall() or []
    conn.close()
    return [_row_to_dict(r) for r in rows]

def get_patron_active_loans(patron_id):
    """
    R6: Return list of active (unreturned) loans for a patron.
    Each item: {book_id, title, author, isbn, borrow_date, due_date}
    """
    if not isinstance(patron_id, str) or not patron_id.isdigit() or len(patron_id) != 6:
        return []

    conn = _acquire_conn(); cur = conn.cursor()
    cur.execute(
        """
        SELECT br.book_id, b.title, b.author, b.isbn, br.borrow_date, br.due_date
        FROM borrow_records br
        JOIN books b ON b.id = br.book_id
        WHERE br.patron_id = ? AND br.return_date IS NULL
        ORDER BY br.borrow_date DESC, br.id DESC
        """,
        (patron_id,),
    )
    rows = cur.fetchall() or []
    conn.close()
    return [_row_to_dict(r) for r in rows]
    
# --- Compatibility aliases for R2 ---
