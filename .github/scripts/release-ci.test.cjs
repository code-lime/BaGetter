const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const crypto = require('node:crypto');

const asset = 'bagetter-linux-x64.tar.gz';
const tag = `ci-v1-${'a'.repeat(64)}`;
const digest = data => `${crypto.createHash('sha256').update(data).digest('hex')} ${process.platform === 'win32' ? '*' : ' '}${asset}\n`;

// Invoked through a temporary gh shim; never calls the real GitHub CLI.
if (process.argv[2] === '--mock-gh') {
  const args = process.argv.slice(3);
  const statePath = process.env.MOCK_STATE;
  const state = JSON.parse(fs.readFileSync(statePath));
  const save = () => fs.writeFileSync(statePath, JSON.stringify(state));
  const out = obj => process.stdout.write(JSON.stringify(obj));
  const endpoint = args.find(a => a.startsWith('repos/') || a.startsWith('https://uploads.github.com/'));
  const method = args.includes('--method') ? args[args.indexOf('--method') + 1] : 'GET';
  state.calls.push({ method, endpoint });
  if (endpoint?.includes('/releases?')) out([state.release && state.listed ? [state.release] : []]);
  else if (endpoint?.endsWith('/releases') && method === 'POST') {
    state.release = { id: 42, tag_name: tag, name: tag, draft: true, prerelease: true, assets: [] };
    out(state.release);
  } else if (endpoint?.match(/\/releases\/assets\/\d+$/)) {
    const id = Number(endpoint.split('/').pop());
    const item = state.release.assets.find(a => a.id === id);
    if (!item) process.exit(1);
    process.stdout.write(Buffer.from(state.data[item.name], 'base64'));
  } else if (endpoint?.includes('uploads.github.com/')) {
    const name = decodeURIComponent(endpoint.split('name=')[1]);
    const input = args[args.indexOf('--input') + 1];
    const data = fs.readFileSync(input);
    state.data[name] = (state.corruptUpload && name === asset ? Buffer.from('corrupt') : data).toString('base64');
    state.release.assets.push({ id: 100 + state.release.assets.length, name, state: 'uploaded' });
    out(state.release.assets.at(-1));
  } else if (endpoint?.endsWith('/releases/42') && method === 'GET') out(state.release);
  else if (endpoint?.endsWith('/releases/42') && method === 'PATCH') {
    state.release.draft = false;
    state.release.tag_name = tag;
    out(state.release);
  } else {
    console.error('Unexpected gh invocation:', args);
    process.exitCode = 1;
  }
  save();
} else {
  const script = path.join(__dirname, 'release-ci.sh');
  function run(initial, archive = 'new build') {
    const dir = fs.mkdtempSync(path.join(os.tmpdir(), 'release-ci-test-'));
    try {
      const bin = path.join(dir, 'bin');
      const work = path.join(dir, 'ci-release');
      fs.mkdirSync(bin); fs.mkdirSync(work);
      fs.writeFileSync(path.join(work, asset), archive);
      const statePath = path.join(dir, 'state.json');
      fs.writeFileSync(statePath, JSON.stringify({ calls: [], data: {}, listed: false, ...initial }));
      // The test runs on Ubuntu; quote paths to retain spaces in checkout locations.
      const quote = s => `'${s.replaceAll("'", "'\\''")}'`;
      const shellPath = s => process.platform === 'win32' ? s.replace(/^([A-Za-z]):/, (_, drive) => `/${drive.toLowerCase()}`).replaceAll('\\', '/') : s;
      fs.writeFileSync(path.join(bin, 'gh'), `#!/usr/bin/env bash\nexec ${quote(shellPath(process.execPath))} ${quote(shellPath(__filename))} --mock-gh "$@"\n`, { mode: 0o755 });
      if (process.env.TEST_JQ_WINDOWS) fs.writeFileSync(path.join(bin, 'jq'), `#!/usr/bin/env bash\nexec ${quote(shellPath(process.env.TEST_JQ_WINDOWS))} -b "$@"\n`, { mode: 0o755 });
      const result = spawnSync(process.env.TEST_BASH || 'bash', [shellPath(script)], { encoding: 'utf8', env: { ...process.env,
        PATH: `${bin}${path.delimiter}${process.env.PATH}`, MOCK_STATE: statePath,
        RUNNER_TEMP: shellPath(dir), BUILD_KEY: 'a'.repeat(64), GITHUB_REPOSITORY: 'owner/repo', GITHUB_SHA: 'b'.repeat(40), GH_TOKEN: 'not-a-secret' } });
      return { result, state: JSON.parse(fs.readFileSync(statePath)) };
    } finally { fs.rmSync(dir, { recursive: true, force: true }); }
  }
  function release(draft, names) {
    const data = Buffer.from('old build');
    const contents = { [asset]: data.toString('base64'), [`${asset}.sha256`]: Buffer.from(digest(data)).toString('base64') };
    return { release: { id: 42, tag_name: tag, name: tag, draft, prerelease: true,
      assets: names.map((name, i) => ({ id: 100 + i, name, state: 'uploaded' })) }, data: contents, listed: true };
  }
  const patched = state => state.calls.filter(c => c.method === 'PATCH');
  test('new invisible draft is published using POST response ID', () => {
    const { result, state } = run({});
    assert.equal(result.status, 0, result.stderr);
    assert.equal(state.release.draft, false);
    assert.equal(patched(state).length, 1);
    assert.equal(state.calls.filter(c => c.method === 'POST' && c.endpoint.endsWith('/releases')).length, 1);
  });
  test('partial draft is resumed with the original archive', () => {
    const { result, state } = run(release(true, [asset]));
    assert.equal(result.status, 0, result.stderr);
    assert.equal(state.release.draft, false);
    assert.equal(Buffer.from(state.data[asset], 'base64').toString(), 'old build');
    assert.equal(Buffer.from(state.data[`${asset}.sha256`], 'base64').toString(), digest('old build'));
  });
  test('published release is idempotent', () => {
    const { result, state } = run(release(false, [asset, `${asset}.sha256`]));
    assert.equal(result.status, 0, result.stderr);
    assert.equal(patched(state).length, 0);
    assert.equal(state.calls.filter(c => c.method === 'POST').length, 0);
  });
  test('corrupted uploaded archive is never published', () => {
    const { result, state } = run({ corruptUpload: true });
    assert.notEqual(result.status, 0);
    assert.equal(state.release.draft, true);
    assert.equal(patched(state).length, 0);
  });
}
