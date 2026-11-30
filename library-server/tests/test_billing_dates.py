from backend.database import get_db_connection


def test_billing_dates(app, client):
    with app.app_context():
        conn = get_db_connection()
        conn.execute("UPDATE borrow_records SET due_date='2026-11-23T00:30:00+00:00', return_date='2026-11-23T05:30:00+00:00' WHERE id=1")
        conn.commit()
        conn.close()
    assert client.get('/api/billing/loans/1').json == {
        'id': 1, 'patron_id': '123456', 'due_date': '2026-11-22', 'returned_date': '2026-11-23'}
    assert client.get('/api/billing/loans/999').status_code == 404
