import assert from 'node:assert/strict';

const origin = new URL(process.argv[2] ?? 'http://127.0.0.1:8080');

async function request(path, options) {
  const response = await fetch(new URL(path, origin), {
    ...options,
    signal: AbortSignal.timeout(5_000),
  });
  assert.ok(response.ok, `${path} returned HTTP ${response.status}`);
  return response;
}

async function chat(message, context) {
  const response = await request('/api/chat', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ message, context }),
  });
  return response.json();
}

const health = await request('/health');
assert.equal((await health.json()).status, 'ready');

const homepage = await request('/');
assert.match(await homepage.text(), /Inventario de sucursales/);
const application = await request('/app.js');
assert.match(application.headers.get('Content-Type'), /javascript/);
await application.arrayBuffer();

const inventory = await request('/api/inventory');
const { items } = await inventory.json();
assert.equal(items.find(row => row.sku === 'FO-120' && row.branch === 'Xela')?.available, 8);

const first = await chat('¿Cuántos FO-120 quedan en Xela?');
assert.equal(first.rows.length, 1);
assert.equal(first.rows[0].available, 8);
const followUp = await chat('¿Y en la otra sucursal?', first.context);
assert.equal(followUp.context.sku, 'FO-120');
assert.equal(followUp.context.branch, 'Totonicapán');
assert.equal(followUp.rows.length, 1);
assert.equal(followUp.rows[0].available, 21);

console.log('The Docker image serves the console, inventory, and contextual chat.');
