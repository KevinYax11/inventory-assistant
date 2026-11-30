const form = document.querySelector('#chat-form');
const input = document.querySelector('#question');
const log = document.querySelector('#conversation');
const status = document.querySelector('#chat-status');
const clear = document.querySelector('#clear');
const contextPanel = document.querySelector('#query-context');
const examples = [...document.querySelectorAll('.examples button')];
const sendButton = document.querySelector('#send');
const stockSearch = document.querySelector('#stock-search');
const lowFilter = document.querySelector('#only-low');
const branchButtons = [...document.querySelectorAll('.branch-filters button')];
const summary = document.querySelector('#stock-summary');
const table = document.querySelector('#stock-table');
const tableHead = document.querySelector('#stock-head');
const tableBody = document.querySelector('#stock-items');
const refresh = document.querySelector('#refresh-stock');
const branchNames = branchButtons.map(button => button.dataset.branch).filter(Boolean);
const queryNames = new Map([['Stock', 'Existencias'], ['LowStock', 'Reposición'], ['Sales', 'Ventas']]);
let chatContext = null;
let sending = false;
let inventory = [];
let stockFailed = false;
let activeBranch = '';

function node(tag, text, className) {
  const element = document.createElement(tag);
  if (text !== undefined) element.textContent = text;
  if (className) element.className = className;
  return element;
}

function message(text, kind, rows = []) {
  const entry = node('article', undefined, 'message ' + kind);
  const author = kind === 'user' ? 'Tú' : 'Asistente';
  entry.append(node('span', author + ': ', 'visually-hidden'), node('p', text));
  if (rows.length) {
    const detail = rows.length === 1 ? '1 registro del inventario' : rows.length + ' registros del inventario';
    entry.append(node('small', 'Fuente: ' + detail, 'evidence'));
  }
  log.append(entry);
  log.scrollTop = log.scrollHeight;
  return entry;
}

function showContext() {
  const details = [
    ['Consulta', queryNames.get(chatContext?.kind)],
    ['Producto', chatContext?.sku],
    ['Sucursal', chatContext?.branch],
    ['Período', chatContext?.days ? chatContext.days + ' días' : null],
  ].filter(([, value]) => value);
  contextPanel.replaceChildren(...details.map(([label, value]) => {
    const item = node('div');
    item.append(node('dt', label), node('dd', value));
    return item;
  }));
  contextPanel.hidden = details.length === 0;
}

async function send(question) {
  if (!question || sending) return;
  const activeControl = document.activeElement;
  sending = true;
  [...examples, clear, sendButton].forEach(button => { button.disabled = true; });
  status.classList.remove('error');
  status.textContent = 'Consultando inventario…';
  input.value = '';
  const pending = message(question, 'user');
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
    showContext();
    message(reply.answer, 'assistant', reply.rows);
    status.textContent = '';
  } catch (error) {
    pending.remove();
    status.classList.add('error');
    status.textContent = error instanceof Error ? error.message : 'Vuelve a intentar la consulta.';
    if (!input.value) input.value = question;
  } finally {
    sending = false;
    [...examples, sendButton].forEach(button => { button.disabled = false; });
    clear.disabled = log.childElementCount === 1;
    if ([input, sendButton, document.body].includes(document.activeElement) && !examples.includes(activeControl)) {
      input.focus({ preventScroll: true });
    }
    else if (examples.includes(activeControl) && document.activeElement === document.body) {
      activeControl.focus({ preventScroll: true });
    }
  }
}

form.addEventListener('submit', event => {
  event.preventDefault();
  void send(input.value.trim());
});
clear.addEventListener('click', () => {
  chatContext = null;
  log.replaceChildren();
  status.classList.remove('error');
  status.textContent = '';
  input.value = '';
  clear.disabled = true;
  showContext();
  message('¿Qué quieres revisar hoy?', 'assistant');
  input.focus();
});
examples.forEach(button => button.addEventListener('click', () => { void send(button.dataset.question); }));

const normalize = value => value.normalize('NFD').replace(/\p{Diacritic}/gu, '').toLocaleLowerCase('es');
const needsAttention = row => row.available < row.minimum;

function renderStock() {
  const columns = activeBranch ? [activeBranch] : branchNames;
  const term = normalize(stockSearch.value.trim());
  const rows = inventory.filter(item => columns.includes(item.branch) &&
    normalize(item.sku + ' ' + item.product).includes(term));
  const products = new Map();
  for (const item of rows) {
    if (!products.has(item.sku)) products.set(item.sku, { name: item.product, stock: new Map() });
    products.get(item.sku).stock.set(item.branch, item);
  }
  const visible = [...products].filter(([, product]) => !lowFilter.checked || [...product.stock.values()].some(needsAttention));
  const headings = node('tr');
  for (const name of ['Producto', ...columns]) {
    const heading = node('th', name);
    heading.scope = 'col';
    headings.append(heading);
  }
  tableHead.replaceChildren(headings);

  tableBody.replaceChildren(...visible.map(([sku, product]) => {
    const line = node('tr');
    const label = node('th', product.name);
    label.scope = 'row';
    label.append(node('small', sku));
    line.append(label);
    for (const branch of columns) {
      const cell = node('td');
      const row = product.stock.get(branch);
      const low = row && needsAttention(row);
      const value = node('span', row ? row.available : 'Sin datos', low ? 'qty low' : 'qty');
      if (low) {
        value.append(node('span', ' Bajo', 'qty-state'), node('span', ', mínimo de ' + row.minimum, 'visually-hidden'));
      }
      cell.append(value);
      line.append(cell);
    }
    return line;
  }));
  table.hidden = visible.length === 0;
  if (stockFailed) summary.textContent = inventory.length
    ? 'No se pudo actualizar. Se muestran los últimos datos cargados.'
    : 'No se pudo cargar el inventario. Usa Actualizar para volver a intentar.';
  else if (!visible.length) summary.textContent = 'No hay productos para estos filtros.';
  else {
    const low = visible.reduce((count, [, product]) => count + [...product.stock.values()].filter(needsAttention).length, 0);
    const count = visible.length === 1 ? '1 producto' : visible.length + ' productos';
    summary.textContent = count + (low === 1 ? ', 1 existencia baja' : ', ' + low + ' existencias bajas');
  }
}

async function loadStock() {
  refresh.disabled = true;
  summary.textContent = 'Cargando inventario…';
  try {
    const response = await fetch('/api/inventory');
    if (!response.ok) throw new Error('Inventory was unavailable.');
    const { items } = await response.json();
    inventory = items;
    stockFailed = false;
    document.querySelector('#product-count').textContent = new Set(items.map(item => item.sku)).size;
    document.querySelector('#branch-count').textContent = new Set(items.map(item => item.branch)).size;
    document.querySelector('#low-count').textContent = items.filter(needsAttention).length;
    document.querySelector('#overview').hidden = false;
  } catch {
    stockFailed = true;
  } finally {
    refresh.disabled = false;
    renderStock();
  }
}

branchButtons.forEach(button => button.addEventListener('click', () => {
  activeBranch = button.dataset.branch;
  branchButtons.forEach(control => control.setAttribute('aria-pressed', String(control === button)));
  renderStock();
}));
stockSearch.addEventListener('input', renderStock);
lowFilter.addEventListener('change', renderStock);
refresh.addEventListener('click', () => { void loadStock(); });
void loadStock();
