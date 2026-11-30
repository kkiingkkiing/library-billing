(() => {
  const form = document.querySelector('#catalog-search');
  if (!form) return;
  const input = form.elements.q;
  const status = document.querySelector('#search-status');
  let timer, controller, composing = false, revision = 0;
  function invalidate() {
    clearTimeout(timer);
    controller?.abort();
    revision++;
  }
  async function search() {
    invalidate();
    const current = revision;
    controller = new AbortController();
    const url = new URL(form.action);
    const query = input.value.trim();
    if (query) url.searchParams.set('q', query);
    status.textContent = 'Searching…';
    try {
      const response = await fetch(url, { signal: controller.signal });
      if (!response.ok) throw new Error('Search failed');
      const doc = new DOMParser().parseFromString(await response.text(), 'text/html');
      if (current !== revision) return;
      const grid = document.querySelector('.book-grid');
      const next = doc.querySelector('.book-grid');
      if (!next) throw new Error('Invalid search response');
      const positions = new Map([...grid.querySelectorAll('[data-book-id]')]
        .map(card => [card.dataset.bookId, card.getBoundingClientRect()]));
      grid.replaceChildren(...next.childNodes);
      document.querySelector('.collection-heading h2').replaceWith(doc.querySelector('.collection-heading h2'));
      document.querySelector('#catalog-pagination').replaceWith(doc.querySelector('#catalog-pagination'));
      if (!matchMedia('(prefers-reduced-motion: reduce)').matches) {
        grid.querySelectorAll('[data-book-id]').forEach(card => {
          const old = positions.get(card.dataset.bookId);
          const now = card.getBoundingClientRect();
          card.animate(old ? [
            { transform: `translate(${old.left - now.left}px, ${old.top - now.top}px)` },
            { transform: 'translate(0, 0)' }
          ] : [{ opacity: 0, transform: 'translateY(10px)' }, { opacity: 1, transform: 'translateY(0)' }],
          { duration: 200, easing: 'ease-out' });
        });
      }
      history.replaceState(null, '', url);
      status.textContent = `${grid.querySelectorAll('[data-book-id]').length} books found.`;
    } catch (error) {
      if (current === revision && error.name !== 'AbortError') {
        status.textContent = 'Search unavailable. Press Search to try again.';
      }
    }
  }
  input.addEventListener('input', () => {
    invalidate();
    if (!composing) timer = setTimeout(search, 150);
  });
  input.addEventListener('compositionstart', () => { composing = true; invalidate(); });
  input.addEventListener('compositionend', () => { composing = false; timer = setTimeout(search, 150); });
  form.addEventListener('submit', event => { event.preventDefault(); if (!composing) search(); });
})();
