'use strict';
const { test } = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { execFileSync } = require('node:child_process');

test('key normalizes text, excludes generated files, and detects source changes', () => {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'bagetter-key-test-'));
  try {
    fs.mkdirSync(path.join(tmp, 'action'));
    fs.mkdirSync(path.join(tmp, 'src', 'project', 'obj'), { recursive: true });
    fs.copyFileSync(path.resolve(__dirname, '../../action/build-key.cjs'), path.join(tmp, 'action', 'build-key.cjs'));
    const source = path.join(tmp, 'src', 'project', 'code.cs');
    const key = () => execFileSync(process.execPath, [path.join(tmp, 'action', 'build-key.cjs')], { encoding: 'utf8' });
    fs.writeFileSync(source, 'one\ntwo\n');
    const initial = key();
    assert.match(initial, /^[0-9a-f]{64}\n$/);
    fs.writeFileSync(source, 'one\r\ntwo\r\n');
    fs.writeFileSync(path.join(tmp, 'src', 'project', 'obj', 'generated.cs'), 'generated');
    fs.writeFileSync(path.join(tmp, 'src', 'project', 'bagetter.db'), 'database');
    assert.equal(key(), initial);
    fs.writeFileSync(source, 'changed\n');
    assert.notEqual(key(), initial);
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
});
