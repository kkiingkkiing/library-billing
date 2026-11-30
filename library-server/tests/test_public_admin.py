from playwright.sync_api import expect


def test_catalog_search_and_mobile_layout(page, live_url):
    page.goto(live_url + '/catalog')
    expect(page.get_by_role('article')).to_have_count(3)
    page.get_by_role('searchbox', name='Browse books').fill('orwell')
    page.get_by_role('button', name='Search', exact=True).click()
    expect(page.get_by_role('article')).to_have_count(1)
    expect(page.get_by_role('article', name='1984', exact=True)).to_be_visible()
    page.goto(live_url + '/catalog')
    page.set_viewport_size({'width': 390, 'height': 844})
    assert page.evaluate('document.documentElement.scrollWidth <= window.innerWidth')


def test_live_search_restores_books_and_waits_for_composition(page, live_url):
    page.goto(live_url + '/catalog?q=1984')
    search = page.get_by_role('searchbox', name='Browse books')
    page.evaluate('window.searchPageMarker = true')
    search.dispatch_event('compositionstart')
    search.fill('한글')
    page.wait_for_timeout(300)
    expect(page.get_by_role('article')).to_have_count(1)
    search.dispatch_event('compositionend')
    expect(page.get_by_role('heading', name='No books found.')).to_be_visible()
    search.fill('')
    expect(page.get_by_role('article')).to_have_count(3)
    assert page.evaluate('window.searchPageMarker') is True


def test_catalog_pagination_and_search_reset(app, page, live_url):
    from backend.database import get_db_connection, search_books_page
    with app.app_context():
        conn = get_db_connection()
        conn.executemany('INSERT INTO books(title,author,isbn,total_copies,available_copies) VALUES(?,?,?,?,?)',
                         [(f'Paging {i:03d}', 'Straße 100%', f'page-{i}', 1, 1) for i in range(50)])
        conn.commit()
        conn.close()
        first, total, _, pages = search_books_page('STRASSE')
        second, _, _, _ = search_books_page('STRASSE', 2)
        assert total == 50 and pages == 3 and len(first) == len(second) == 24
        assert not {b['id'] for b in first} & {b['id'] for b in second}
        assert search_books_page('%')[1] == 50
        assert search_books_page('Paging', 999)[2] == 3
        assert search_books_page('Paging', -1)[2] == 1
    page.goto(live_url + '/catalog?q=Paging')
    expect(page.get_by_role('article')).to_have_count(24)
    page.get_by_role('link', name='Next', exact=True).click()
    expect(page.locator('#catalog-pagination')).to_contain_text('Page 2 of 3')
    page.get_by_role('searchbox').fill('Paging 049')
    expect(page.get_by_role('article')).to_have_count(1)
    expect(page.locator('#catalog-pagination')).to_contain_text('Page 1 of 1')
    page.get_by_role('searchbox').fill('')
    expect(page.get_by_role('article')).to_have_count(24)
    expect(page.locator('#catalog-pagination')).to_contain_text('Page 1 of 3')


def test_return_list_requires_service_credential(app, client):
    path = '/api/billing/returned-loans'
    assert client.get(path).status_code == 401
    assert client.get(path, headers={'X-Service-Token': 'wrong'}).status_code == 401
    assert client.get(path, headers={'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']}).json == []


