const { test } = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { options, browserLink, startHost } = require('../app/host.cjs');

test('only validated Atlas port and directory options reach the bundled server', () => {
  assert.equal(options([]).origin, 'http://127.0.0.1:5188');
  assert.deepEqual(options(['--service', '--mcp', '--urls', 'ignored', '--data-dir', 'My Atlas', '--port', '5300']), {
    origin: 'http://127.0.0.1:5300',
    args: ['--desktop-host', '--port', '5300', '--data-dir', path.resolve('My Atlas')],
  });
  for (const port of ['', '-1', '0', '65536', '80.1', '1/other']) assert.throws(() => options(['--port', port]));
  assert.throws(() => options(['--data-dir']));
});

test('open only ordinary web links and the exact browser sign-in page', () => {
  const { origin } = options([]);
  for (const value of ['file:///tmp/test', 'javascript:alert(0)', 'custom:test', 'https://user:secret@example.org',
    origin + '/api/library', origin + '/?connect=chatgpt&next=elsewhere', 'about:blank', 'invalid'])
    assert.equal(browserLink(value, origin), undefined);
  for (const valid of ['https://example.org/article', origin + '/?connect=chatgpt'])
    assert.equal(browserLink(valid, origin), valid);
});

test('an early backend exit cannot be mistaken for successful startup', async () => {
  const host = startHost(process.execPath, ['-e', 'console.log("unrelated log")']);
  await assert.rejects(host.ready, /did not start/);
  await host.stop();
});

test('closing the private input pipe releases the owned child', async () => {
  const host = startHost(process.execPath, ['-e',
    'process.stdin.resume(); process.stdin.on("end", () => process.exit(0)); console.log("ATLAS_DESKTOP_READY");']);
  await host.ready;
  await host.stop();
  assert.equal(await host.exited, 0);
});
