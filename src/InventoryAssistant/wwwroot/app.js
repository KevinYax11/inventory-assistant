const form = document.querySelector('#chat-form');
const input = document.querySelector('#question');
const log = document.querySelector('#conversation');
const status = document.querySelector('#chat-status');
const clear = document.querySelector('#clear');
const controls = [...document.querySelectorAll('.examples button'), clear, document.querySelector('#send')];
let chatContext = null;
let sending = false;

function message(text, kind, rows = []) {
  const entry = document.createElement('article');
  entry.className = 'message ' + kind;
  const paragraph = document.createElement('p');
  paragraph.textContent = text;
  entry.append(paragraph);
  if (rows.length) {
    const evidence = document.createElement('small');
    evidence.className = 'evidence';
    evidence.textContent = rows.length === 1 ? 'Fuente: 1 registro del inventario' : 'Fuente: ' + rows.length + ' registros del inventario';
    entry.append(evidence);
  }
  log.append(entry);
  log.scrollTop = log.scrollHeight;
}

async function send(question) {
  if (!question || sending) return;
  sending = true;
  controls.forEach(button => { button.disabled = true; });
  status.classList.remove('error');
  status.textContent = 'Consultando inventario…';
  input.value = '';
  message(question, 'user');
  try {
    const response = await fetch('/api/chat', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ message: question, context: chatContext }),
    });
    if (!response.ok) {
      throw new Error(response.status === 429 ? 'Espera un momento antes de enviar otra consulta.' :
        'No pudimos consultar el inventario. Vuelve a intentar.');
    }
    const reply = await response.json();
    chatContext = reply.context;
    message(reply.answer, 'assistant', reply.rows);
    status.textContent = '';
  } catch (error) {
    status.classList.add('error');
    status.textContent = error.message;
    input.value = question;
  } finally {
    sending = false;
    controls.forEach(button => { button.disabled = false; });
    input.focus({ preventScroll: true });
  }
}

form.addEventListener('submit', event => {
  event.preventDefault();
  void send(input.value.trim());
});
clear.addEventListener('click', () => {
  chatContext = null;
  log.replaceChildren();
  status.textContent = '';
  input.value = '';
  message('¿Qué quieres revisar hoy?', 'assistant');
  input.focus();
});
document.querySelectorAll('.examples button').forEach(button =>
  button.addEventListener('click', () => { void send(button.textContent.trim()); }));

async function loadStock() {
  const summary = document.querySelector('#stock-summary');
  const body = document.querySelector('#stock-items');
  try {
    const response = await fetch('/api/inventory');
    if (!response.ok) throw new Error();
    const { items } = await response.json();
    const products = new Map();
    for (const item of items) {
      if (!products.has(item.sku)) products.set(item.sku, { name: item.product, stock: new Map() });
      products.get(item.sku).stock.set(item.branch, item);
    }
    for (const [sku, product] of products) {
      const line = document.createElement('tr');
      const name = document.createElement('th');
      name.scope = 'row';
      name.textContent = product.name;
      const reference = document.createElement('small');
      reference.textContent = sku;
      name.append(reference);
      line.append(name);
      for (const branch of ['Xela', 'Totonicapán']) {
        const cell = document.createElement('td');
        const row = product.stock.get(branch);
        const value = document.createElement('span');
        const low = row && row.available < row.minimum;
        value.className = low ? 'qty low' : 'qty';
        value.textContent = row?.available ?? '—';
        if (low) value.setAttribute('aria-label', row.available + ' unidades, por debajo del mínimo de ' + row.minimum);
        cell.append(value);
        line.append(cell);
      }
      body.append(line);
    }
    const low = items.filter(item => item.available < item.minimum).length;
    summary.textContent = low === 1 ? '1 existencia por debajo del mínimo' : low + ' existencias por debajo del mínimo';
  } catch {
    summary.textContent = 'No pudimos cargar el inventario. Recarga la página para volver a intentar.';
  }
}
void loadStock();
