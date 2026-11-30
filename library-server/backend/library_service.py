"""
Library Service Module - Business Logic Functions
Contains all the core business logic for the Library Management System
"""

import math
from datetime import datetime, timedelta
from typing import Dict, List, Optional, Tuple, Any
import sqlite3
from backend.library_clock import library_now
from backend.database import (
    get_book_by_id, get_patron_borrow_count,
    insert_borrow_record, update_book_availability,
    update_borrow_record_return_date, get_all_books
)

# --- Late fee policy (R5) ---
LATE_FEE_PER_DAY = 0.5
LATE_FEE_MAX = 20.0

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


def calculate_late_fee_for_book(patron_id, book_id):
    """
    R5: Calculate late fee for an active borrow (unreturned) of a patron & book.
    Returns dict:
      {
        "status": "ok" | "not_found" | "no_active_record",
        "days_overdue": int,
        "fee": float,
        "currency": "USD",
        "due_date": "YYYY-MM-DD",
      }
    """
    # validate
    if not isinstance(patron_id, str) or not patron_id.isdigit() or len(patron_id) != 6:
      return {"status": "not_found"}
    try:
      book_id = int(book_id)
    except Exception:
      return {"status": "not_found"}
    
    from datetime import datetime, timezone
    conn = _acquire_conn(); cur = conn.cursor()
    
    # latest active borrow
    cur.execute(
      """
      SELECT id, due_date
      FROM borrow_records
      WHERE patron_id = ? AND book_id = ? AND return_date IS NULL
      ORDER BY id DESC LIMIT 1
      """,
      (patron_id, book_id),
    )
    rec = cur.fetchone()
    conn.close()
    if rec is None:
      return {"status": "no_active_record"}
    
    due_str = rec["due_date"] if hasattr(rec, "keys") else rec[1]
    try:
      due_dt = datetime.strptime(due_str, "%Y-%m-%d").replace(tzinfo=timezone.utc)
    except Exception:
      try:
        due_dt = datetime.fromisoformat(due_str).astimezone(timezone.utc)
      except Exception:
        return {"status": "not_found"}
    
    today = datetime.now(timezone.utc)
    days_overdue = max((today.date() - due_dt.date()).days, 0)
    fee = min(days_overdue * LATE_FEE_PER_DAY, LATE_FEE_MAX)
    return {
      "status": "ok",
      "days_overdue": int(days_overdue),
      "fee": float(fee),
      "currency": "USD",
      "due_date": due_str,
    }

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

def delete_book(book_id):

    """
    R7: Safely delete a book when there are no active borrow records.
    Returns (True, msg) on success, (False, reason) on failure.
    """
    try:
        book_id = int(book_id)
    except Exception:
        return (False, "Invalid book_id")

    conn = _acquire_conn(); cur = conn.cursor()

    # 활성 대출 존재 여부 확인
    cur.execute(
        "SELECT COUNT(1) FROM borrow_records WHERE book_id=? AND return_date IS NULL",
        (book_id,),
    )
    cnt = cur.fetchone()
    if cnt is None:
        cnt_val = 0
    else:
        try:
            # sqlite3.Row supports index access reliably
            cnt_val = cnt[0]
        except Exception:
            # fallback to dict conversion
            cnt_val = list(dict(cnt).values())[0]
    if cnt_val and int(cnt_val) > 0:
        return (False, "Cannot delete: active borrow records exist.")

    # 실제 삭제
    cur.execute("DELETE FROM books WHERE id = ?", (book_id,))
    if cur.rowcount == 0:
        return (False, "Book not found.")
    conn.commit()
    return (True, "Book deleted.")

def pay_late_fees(patron_id: str, book_id: int, payment_gateway) -> Dict[str, Any]:
    """
    Calculate late fee (stubbed in tests) and charge via external payment gateway (mocked in tests).
    Returns a normalized dict so tests can assert consistently.
    """
    # 내부 late fee 계산은 A3 테스트에서 stub으로 대체됩니다.
    info = calculate_late_fee_for_book(patron_id, book_id)  # type: ignore

    # 방어적 처리: 상태값/형태가 이상하면 미활성으로 간주
    if not isinstance(info, dict) or info.get("status") != "ok":
        return {"status": "no_active_record"}

    fee = float(info.get("fee", 0.0) or 0.0)
    currency = info.get("currency") or "USD"

    # 0원이면 결제 호출 없이 단축
    if fee <= 0:
        return {"status": "no_payment_needed", "fee": 0.0, "currency": currency}

    # 외부 결제(여긴 mock 대상): 인자 전달이 핵심
    result = payment_gateway.process_payment(
        patron_id=patron_id,
        book_id=book_id,
        amount=fee,
        currency=currency,
    )

    # 다양한 응답 형식 대응
    status = None
    txid = None
    if isinstance(result, dict):
        status = result.get("status")
        txid = result.get("transaction_id")
    elif isinstance(result, bool):
        status = "success" if result else "declined"

    if status in {"success", "ok", "paid", "completed"}:
        return {"status": "paid", "fee": fee, "currency": currency, "transaction_id": txid}
    else:
        return {"status": status or "declined", "fee": fee, "currency": currency, "transaction_id": txid}
    
def refund_late_fee_payment(
    transaction_id: str,
    amount: float,
    payment_gateway,
    currency: Optional[str] = "USD",
) -> Dict[str, Any]:
    """
    A3: Refund a previously paid late fee via the external payment gateway.
    - 외부 결제 게이트웨이 호출부는 mock 대상으로 테스트
    - 0 이하 금액 또는 빈 transaction_id면 게이트웨이 호출 없이 단축
    반환 예시:
      {"status": "refunded", "refund_id": "...", "amount": 7.5, "currency": "USD"}
      {"status": "declined", "error": "..."}
      {"status": "no_refund_needed"}  # 금액이 0 이하일 때
    """
    # 가벼운 검증 & 단축 경로
    if not transaction_id or str(transaction_id).strip() == "":
        return {"status": "invalid", "message": "transaction_id required"}
    try:
        amt = float(amount)
    except Exception:
        return {"status": "invalid", "message": "invalid amount"}
    if not math.isfinite(amt) or math.isnan(amt):
        return {"status": "invalid", "message": "invalid amount"}

    if amt <= 0:
        return {"status": "no_refund_needed"}

    # 외부 게이트웨이 호출(여기는 mock으로 호출/인자 검증)
    result = payment_gateway.refund_payment(
        transaction_id=transaction_id,
        amount=amt,
        currency=currency,
    )

    # 다양한 응답형(dict/bool 등) 대응
    status = None
    refund_id = None
    if isinstance(result, dict):
        status = result.get("status")
        refund_id = result.get("refund_id")
    elif isinstance(result, bool):
        status = "success" if result else "declined"

    if status in {"success", "ok", "refunded", "completed"}:
        return {
            "status": "refunded",
            "refund_id": refund_id,
            "amount": amt,
            "currency": currency or "USD",
        }
    else:
        # 실패/거절 케이스 통합
        return {
            "status": status or "declined",
            "error": (result.get("error") if isinstance(result, dict) else None),
        }
    
# --- Compatibility aliases for R2 ---
def search_books(query: str):
    return search_books_in_catalog(query, "title")

def search_book(query: str):
    return search_books_in_catalog(query, "title")
