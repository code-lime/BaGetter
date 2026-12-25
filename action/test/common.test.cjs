const { test } = require('node:test');
const assert = require('node:assert/strict');
const { assertLive, endpoint, processIdentity, remainingTime, removeJob, saveArchive, stop, verifiedArchive, writableCacheDirectory } = require('../../dist/common.js');

test('accepts only matching loopback endpoint', () => {
  assert.equal(endpoint({pid: 123, url: 'http://127.0.0.1:1234'}, 123), 'http://127.0.0.1:1234');
  for (const value of [
    {pid: 124, url: 'http://127.0.0.1:1234'},
    {pid: 123, url: 'http://localhost:1234'},
    {pid: 123, url: 'http://127.0.0.1:1234/other'},
    {pid: 123, url: 'https://127.0.0.1:1234'},
    {pid: 123, url: 'http://127.0.0.1'},
  ]) assert.throws(() => endpoint(value, 123));
});

test('does not delete outside runner temp', () => {
  process.env.RUNNER_TEMP = require('node:os').tmpdir();
  assert.throws(() => removeJob(process.env.RUNNER_TEMP));
  assert.throws(() => removeJob(require('node:path').join(process.env.RUNNER_TEMP, 'unrelated')));
});

test('unknown process has no identity', () => {
  assert.equal(processIdentity(2147483647), undefined);
  assert.throws(() => assertLive(2147483647, 'old'), /exited/);
});

test('deadline is enforced', () => {
  assert.throws(() => remainingTime(Date.now() - 1), /timed out/);
  assert.ok(remainingTime(Date.now() + 10000) > 0);
});

test('digest validates downloaded and cached bytes', () => {
  const bytes = Buffer.from('archive');
  const digest = 'sha256:' + require('node:crypto').createHash('sha256').update(bytes).digest('hex');
  assert.equal(verifiedArchive(bytes, digest), true);
  assert.equal(verifiedArchive(Buffer.from('corrupt cache'), digest), false);
  assert.equal(verifiedArchive(bytes, 'sha256:invalid'), false);
});

test('cleanup ignores a stale process identity', async () => {
  await stop(process.pid, 'not-the-current-process');
  await stop(0, 'not-a-valid-identity');
  await stop(2147483647, 'already-exited');
});

test('unavailable cache is nonfatal and removes its staging directory on failure', () => {
  const fs = require('node:fs');
  const path = require('node:path');
  const dir = fs.mkdtempSync(path.join(require('node:os').tmpdir(), 'bagetter-cache-test-'));
  try {
    const file = path.join(dir, 'not-a-directory');
    fs.writeFileSync(file, 'original');
    assert.equal(writableCacheDirectory(path.join(file, 'cache')), false);
    assert.equal(saveArchive(path.join(file, 'archive'), Buffer.from('new')), false);
    const destinationDirectory = path.join(dir, 'destination-directory');
    fs.mkdirSync(destinationDirectory);
    assert.equal(saveArchive(destinationDirectory, Buffer.from('new')), false);
    assert.deepEqual(fs.readdirSync(dir).sort(), ['destination-directory', 'not-a-directory']);
    assert.equal(fs.readFileSync(file, 'utf8'), 'original');
    assert.equal(writableCacheDirectory(path.join(dir, 'valid-cache')), true);
  } finally { fs.rmSync(dir, {recursive: true, force: true}); }
});

test('unsupported GitHub storage API base URL is not exposed or passed', () => {
  const fs = require('node:fs');
  const path = require('node:path');
  const root = path.join(__dirname, '../..');
  assert.doesNotMatch(fs.readFileSync(path.join(root, 'action.yml'), 'utf8'), /api-base-url/i);
  assert.doesNotMatch(fs.readFileSync(path.join(root, 'dist/main.js'), 'utf8'), /Storage__ApiBaseUrl/i);
});
