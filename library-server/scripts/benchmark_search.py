"""Disposable catalog benchmark; run from repo root with .venv/bin/python."""
import json
import sqlite3
import statistics
import sys
import tempfile
import threading
import time
from pathlib import Path
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from app import create_app
from werkzeug.serving import make_server, WSGIRequestHandler
from playwright.sync_api import sync_playwright

class QuietHandler(WSGIRequestHandler):
    def log_request(self, *args, **kwargs):
        pass

results = []
with tempfile.TemporaryDirectory(prefix='library-search-bench-') as temp:
    app = create_app({'TESTING': True, 'DATABASE': temp + '/bench.db'})
    server = make_server('127.0.0.1', 0, app, threaded=True, request_handler=QuietHandler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        with sync_playwright() as p:
            browser = p.chromium.launch()
            for size in (100, 1000, 10000, 100000):
                with sqlite3.connect(temp + '/bench.db') as db:
                    db.execute('DELETE FROM borrow_records')
                    db.execute('DELETE FROM books')
                    db.executemany('INSERT INTO books(title,author,isbn,total_copies,available_copies) VALUES(?,?,?,?,?)',
                        ((f'Book {i:06d}', f'Author {i % 100}', f'bench-{i}', 3, 3) for i in range(size)))
                row = {'books': size, 'server': {}}
                with app.test_client() as client:
                    # Pagination bounds the HTML response at every database size.
                    for label, query in [('one_match', 'Book 000042'), ('no_match', 'absent'), ('all', '')]:
                        
                        timings = []
                        for _ in range(3):
                            start = time.perf_counter()
                            response = client.get('/catalog', query_string={'q': query})
                            timings.append((time.perf_counter() - start) * 1000)
                            assert response.status_code == 200
                        row['server'][label] = {'median_ms': round(statistics.median(timings), 1),
                                                'html_bytes': len(response.data)}
                # Each browser view now contains at most 24 cards.
                if size <= 100000:
                    page = browser.new_page()
                    page.set_default_timeout(20000)
                    page.goto(f'http://127.0.0.1:{server.server_port}/catalog?q=Book+000042')
                    page.evaluate('''() => {window.longTasks=[]; new PerformanceObserver(list => {
                        window.longTasks.push(...list.getEntries().map(x => x.duration));
                    }).observe({type:'longtask', buffered:false});}''')
                    start = time.perf_counter()
                    page.get_by_role('searchbox').fill('')
                    try:
                        page.wait_for_function('(n) => document.querySelector("#search-status").textContent === `${n} books found.`', arg=min(size, 24))
                        page.wait_for_timeout(250)
                        row['browser'] = {'clear_to_all_ms': round((time.perf_counter()-start)*1000, 1),
                            'cards': page.locator('.book-tile').count(),
                            'long_tasks_ms': page.evaluate('window.longTasks.map(x => Math.round(x))')}
                        start = time.perf_counter()
                        page.get_by_role('searchbox').fill('Book 000042')
                        page.wait_for_function('document.querySelector("#search-status").textContent === "1 books found."')
                        row['browser']['narrow_to_one_ms'] = round((time.perf_counter()-start)*1000, 1)
                    except Exception as error:
                        row['browser'] = {'error': type(error).__name__, 'limit_seconds': 20}
                    finally:
                        page.close()
                results.append(row)
                print(json.dumps(row), flush=True)
            browser.close()
    finally:
        server.shutdown()
        thread.join()
Path('docs/search-benchmark-after.json').write_text(json.dumps(results, indent=2) + '\n')
