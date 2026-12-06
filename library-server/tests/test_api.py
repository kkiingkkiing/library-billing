from concurrent.futures import ThreadPoolExecutor
from backend.database import get_db_connection


def test_borrow_return_and_duplicate_protection(client):
    loan = {'patron_id': '654321', 'book_id': 1}
    assert client.post('/api/loans', json=loan).status_code == 200
    assert client.get('/api/books/1').json['book']['available_copies'] == 2
    assert len(client.get('/api/loans/654321').json['loans']) == 1
    assert client.post('/api/loans', json=loan).status_code == 409
    assert client.post('/api/returns', json=loan).status_code == 200
    assert client.get('/api/loans/654321').json['loans'] == []
    assert client.get('/api/books/1').json['book']['available_copies'] == 3
    assert client.post('/api/returns', json=loan).status_code == 409
    assert client.get('/api/books/1').json['book']['available_copies'] == 3


def test_validation_and_unavailable(client):
    for body in [None, [], {'patron_id': 123456, 'book_id': 1}, {'patron_id': '123456', 'book_id': True}, {'patron_id': '１２３４５６', 'book_id': 1}]:
        assert client.post('/api/loans', json=body).status_code == 400
    assert client.get('/api/loans/invalid').status_code == 400
    assert client.post('/api/loans', json={'patron_id': '654321', 'book_id': 3}).status_code == 409
    assert client.post('/api/loans', json={'patron_id': '654321', 'book_id': 999}).status_code == 404


def test_last_copy_cannot_be_borrowed_twice(app):
    with app.app_context():
        conn = get_db_connection()
        conn.execute('UPDATE books SET available_copies=1 WHERE id=1')
        conn.commit()
        conn.close()
    def borrow(patron):
        with app.test_client() as c:
            return c.post('/api/loans', json={'patron_id': patron, 'book_id': 1}).status_code
    with ThreadPoolExecutor(max_workers=2) as pool:
        assert sorted(pool.map(borrow, ['111111', '222222'])) == [200, 409]
    with app.test_client() as c:
        assert c.get('/api/books/1').json['book']['available_copies'] == 0


def test_limit_and_transaction_rollback(app, client):
    with app.app_context():
        conn = get_db_connection()
        for n in range(5):
            conn.execute("INSERT INTO borrow_records(patron_id,book_id,borrow_date,due_date) VALUES('111111',2,'2026-01-01','2026-01-15')")
        conn.execute("CREATE TRIGGER fail_inventory BEFORE UPDATE ON books BEGIN SELECT RAISE(ABORT, 'test failure'); END")
        conn.commit()
        conn.close()
    assert client.post('/api/loans', json={'patron_id':'111111','book_id':1}).status_code == 409
    import sqlite3, pytest
    with pytest.raises(sqlite3.IntegrityError):
        client.post('/api/loans', json={'patron_id':'222222','book_id':1})
    assert client.get('/api/loans/222222').json['loans'] == []
    assert client.get('/api/books/1').json['book']['available_copies'] == 3


def test_obsolete_coursework_api_routes_are_removed(client):
    assert client.get('/api/late_fee/654321/1').status_code == 404
    assert client.get('/api/search?q=book').status_code == 404
