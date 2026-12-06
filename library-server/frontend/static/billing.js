const notice = document.querySelector('#notice');
const config = window.billingConfig || {};
const prefix = config.prefix || '';
const member = config.member || '';
let generation = 0;
const money = amount => `${Number(amount).toFixed(2)} USD`;
async function api(path, body) {
  const response = await fetch(prefix + path, body === undefined ? {} : {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': document.querySelector('meta[name=csrf-token]')?.content || '' }, body: JSON.stringify(body)
  });
  const data = await response.json().catch(() => null);
  if (!response.ok) throw new Error(data?.error || data?.detail || `Request failed (${response.status})`);
  return data;
}
function element(tag, text, parent) {
  const item = document.createElement(tag); item.textContent = text; parent.append(item); return item;
}
function button(label, parent, action) {
  const item = element('button', label, parent);
  item.onclick = async () => {
    item.disabled = true;
    try { await action(); } catch (error) { notice.textContent = error.message; }
    finally { item.disabled = false; }
  };
}
function pendingKey(id) { return `library-payment-v1:${id}`; }
function renderInvoice(details, parent) {
  const { invoice, payment, balance, status } = details;
  const card = element('article', '', parent);
  element('h3', `Loan #${invoice.loanId}`, card);
  const facts = element('dl', '', card);
  for (const [label, value] of [
    ['Due date', invoice.dueDate], ['Return date', invoice.returnedDate],
    ['Calculation', `${invoice.daysOverdue} days × ${money(invoice.dailyRate)} (cap ${money(invoice.maximumFee)})`],
    ['Invoice amount', money(invoice.amount)], ['Balance', money(balance)],
    ['Status', { paid: 'Paid', unpaid: 'Unpaid', no_payment_required: 'No payment required', waived: 'Waived',
      void: 'Void', refunded: 'Refunded', partially_refunded: 'Partially refunded' }[status]]
  ]) { element('dt', label, facts); element('dd', value, facts); }
  for (const adjustment of details.adjustments || [])
    element('p', `${adjustment.kind[0].toUpperCase()}${adjustment.kind.slice(1)} ${money(adjustment.amount)} · ${adjustment.reason}`, card);
  if (payment) {
    element('p', `Demo payment receipt: ${payment.requestId} · ${payment.paidAt}`, card);
    localStorage.removeItem(pendingKey(invoice.loanId));
  }
  if (status !== 'unpaid') return;
  const key = pendingKey(invoice.loanId);
  const pending = localStorage.getItem(key);
  if (pending) element('p', 'A previous payment request is pending. Check its status or retry the same request.', card);
  button(pending ? 'Retry payment' : 'Pay in full (demo)', card, async () => {
    const requestId = localStorage.getItem(key) || crypto.randomUUID();
    // Persist before sending so refresh/response loss reuses the same request.
    localStorage.setItem(key, requestId);
    try {
      await api(`/api/invoices/${invoice.loanId}/payments`, { requestId, amount: balance, currency: invoice.currency });
      localStorage.removeItem(key);
      notice.textContent = 'Demo payment complete. No real money was charged.';
    } catch (error) {
      notice.textContent = `Payment status needs checking. ${error.message}`;
    }
    await load();
  });
  if (pending) button('Check payment status', card, async () => {
    const response = await fetch(`${prefix}/api/payments/${pending}`);
    if (response.status === 404) {
      notice.textContent = 'No payment has been recorded yet. You can retry the same request.';
      return;
    }
    if (!response.ok) throw new Error('Unable to check payment status. Please try again shortly.');
    localStorage.removeItem(key);
    notice.textContent = 'Your previous payment was completed.';
    await load();
  });
}
async function load() {
  if (!member) return;
  const current = ++generation, selectedMember = member;
  loadActive(current, selectedMember);
  loadHistory(current, selectedMember);
  const list = document.querySelector('#invoices');
  try {
    const invoices = await api(`/api/members/${selectedMember}/invoices`);
    if (current !== generation) return;
    list.replaceChildren();
    invoices.forEach(invoice => renderInvoice(invoice, list));
    if (!invoices.length) element('p', 'No invoices yet.', list);
  } catch (error) {
    if (current !== generation) return;
    list.replaceChildren();
    element('p', `Unable to load invoices: ${error.message}`, list);
  }
}

async function libraryApi(path, body) {
  const response = await fetch(path, body === undefined ? {} : {
    method: 'POST', headers: {'Content-Type': 'application/json', 'X-CSRF-Token': document.querySelector('meta[name=csrf-token]')?.content || ''}, body: JSON.stringify(body)
  });
  const data = await response.json();
  if (!response.ok) throw new Error(data.error || 'Library request failed.');
  return data;
}
async function loadActive(current, selectedMember) {
  const container = document.querySelector('#active-loans');
  try {
    const data = await libraryApi(`/api/billing/members/${selectedMember}/active`);
    const quotes = await Promise.allSettled(data.loans.map(loan => api(`/api/loans/${loan.id}/quote`)));
    if (generation !== current) return;
    container.replaceChildren();
    element('p', `As of: ${data.assessed_date} (Toronto)`, container);
    if (!data.loans.length) element('p', 'No active loans. Find your next read in the catalog.', container);
    data.loans.forEach((loan, index) => {
      const card = element('article', '', container);
      element('h3', loan.title, card);
      element('p', `Due: ${loan.due_date.slice(0, 10)}`, card);
      const result = quotes[index];
      if (result.status === 'fulfilled') {
        element('p', `Estimated fee: ${money(result.value.amount)} · ${result.value.daysOverdue} days overdue`, card);
      } else element('p', `Unable to load fee: ${result.reason.message}`, card);
      button('Return book', card, async () => {
        await libraryApi('/api/returns', {patron_id: selectedMember, book_id: loan.book_id});
        notice.textContent = 'Book returned successfully.';
        await load();
      });
    });
  } catch (error) {
    if (generation !== current) return;
    container.replaceChildren(); element('p', error.message, container);
  }
}
load();

async function loadHistory(current, selectedMember) {
  const container = document.querySelector('#returned-history');
  if (!container) return;
  try {
    const data = await libraryApi(`/api/billing/members/${selectedMember}/history`);
    if (generation !== current) return;
    container.replaceChildren();
    if (!data.loans.length) element('p', 'No returned books yet.', container);
    for (const loan of data.loans) {
      const card = element('article', '', container);
      element('h3', loan.title, card);
      element('p', loan.author, card);
      element('p', `Borrowed: ${loan.borrow_date || 'Unknown'}`, card);
      element('p', `Returned: ${loan.return_date || 'Unknown'}`, card);
      const duration = loan.days_borrowed === null ? 'Unknown' :
        loan.days_borrowed === 0 ? 'Same day (0 days)' : `${loan.days_borrowed} ${loan.days_borrowed === 1 ? 'day' : 'days'}`;
      element('p', `Borrowing period: ${duration}`, card);
    }
  } catch (error) {
    if (generation !== current) return;
    container.replaceChildren();
    element('p', `Unable to load history: ${error.message}`, container);
  }
}
