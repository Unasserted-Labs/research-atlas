const { test } = require('node:test');
const assert = require('node:assert/strict');
const path = require('node:path');
const { options, browserLink, startHost, folderPicker } = require('../app/host.cjs');

test('only validated Atlas port and directory options reach the bundled server', () => {
  assert.equal(options([]).origin, 'http://127.0.0.1:5188');
  assert.deepEqual(options(['--service', '--project-mcp', '--urls', 'ignored', '--data-dir', 'My Atlas', '--port', '5300']), {
    origin: 'http://127.0.0.1:5300',
    args: ['--desktop-host', '--port', '5300', '--data-dir', path.resolve('My Atlas')],
  });
  for (const port of ['', '-1', '0', '65536', '80.1', '1/other']) assert.throws(() => options(['--port', port]));
  assert.throws(() => options(['--data-dir']));
});

test('open only external web links from the desktop shell', () => {
  const { origin } = options([]);
  for (const value of ['file:///tmp/test', 'javascript:alert(0)', 'custom:test', 'https://user:secret@example.org',
    origin + '/api/projects', origin + '/', 'about:blank', 'invalid'])
    assert.equal(browserLink(value, origin), undefined);
  for (const valid of ['https://example.org/article', 'http://example.org/review'])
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

test('only the active main frame can open one native folder dialog and receive its result', async () => {
  const { origin } = options([]);
  const frame = { url: origin + '/' };
  const contents = { mainFrame: frame };
  const window = { isDestroyed: () => false, webContents: contents };
  let finish;
  const choose = folderPicker(window, origin, {
    showOpenDialog(parent, config) {
      assert.equal(parent, window);
      assert.deepEqual(config.properties, ['openDirectory']);
      return new Promise(resolve => {finish = resolve;});
    },
  });
  const event = {sender: contents, senderFrame: frame};
  assert.equal(await choose({...event, sender: {}}), null);
  assert.equal(await choose({...event, senderFrame: {...frame}}), null);
  for (const url of ['data:text/html,loading', 'http://127.0.0.1:5300/', 'https://example.org/']) {
    frame.url = url;
    assert.equal(await choose(event), null);
  }
  frame.url = origin + '/';
  const pending = choose(event);
  assert.equal(await choose(event), null);
  contents.mainFrame = {...frame};
  finish({canceled: false, filePaths: ['/somewhere']});
  assert.equal(await pending, null);
  contents.mainFrame = frame;
  const canceled = choose(event);
  finish({canceled: true, filePaths: []});
  assert.equal(await canceled, null);
  const selection = choose(event);
  finish({canceled: false, filePaths: ['/project']});
  assert.equal(await selection, '/project');
});
