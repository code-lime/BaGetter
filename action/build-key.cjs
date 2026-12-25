'use strict';

// Works from both an Actions source archive and a checkout, without Git.
const fs = require('node:fs');
const path = require('node:path');
const crypto = require('node:crypto');
const root = path.resolve(__dirname, '..');
const files = [];
const excluded = new Set(['bin', 'obj', 'node_modules', '.git', '.vs', '.idea', 'debug', 'release', 'artifacts', 'publish', 'generated_code', 'logs', 'work', 'testresults']);
const textExtensions = new Set(['.cs', '.cshtml', '.csproj', '.props', '.targets', '.json', '.config', '.yml', '.yaml', '.js', '.cjs', '.ts', '.css', '.svg', '.txt', '.md', '.xaml', '.sh', '.map']);
const sourceExtensions = new Set([...textExtensions, '.eot', '.ico', '.png', '.ttf', '.woff', '.woff2']);
function walk(relative) {
  const absolute = path.join(root, relative);
  if (!fs.existsSync(absolute)) return;
  const stat = fs.lstatSync(absolute);
  if (stat.isSymbolicLink()) throw new Error(`Unexpected symlink: ${relative}`);
  if (stat.isDirectory()) {
    for (const entry of fs.readdirSync(absolute)) {
      if (!excluded.has(entry.toLowerCase())) walk(`${relative}/${entry}`);
    }
  } else if (stat.isFile()) {
    const name = path.basename(relative).toLowerCase();
    if (relative.startsWith('src/') && (!sourceExtensions.has(path.extname(name)) || name.endsWith('.nuget.props') || name.endsWith('.nuget.targets') || name === 'orleans.codegen.cs' || name === 'appsettings.development.json')) return;
    files.push(relative);
  }
}
for (const input of ['src', 'action/src', 'action/test', 'action/build-key.cjs', 'action/build.cjs',
  'action/package.json', 'action/package-lock.json', 'action/tsconfig.json',
  'dist/main.js', 'dist/cleanup.js', 'dist/common.js', 'action.yml', 'global.json',
  'Directory.Packages.props', 'nuget.config', '.github/workflows/main.yml',
  '.github/scripts/release-ci.sh', '.github/scripts/smoke-ci.sh']) walk(input);
files.sort();
const hash = crypto.createHash('sha256');
for (const file of files) {
  let contents = fs.readFileSync(path.join(root, file));
  // Git's text checkout settings can change line endings; binary data is untouched.
  if (path.basename(file) === '.gitignore' || textExtensions.has(path.extname(file).toLowerCase())) {
    contents = Buffer.from(contents.toString('utf8').replace(/\r\n/g, '\n'), 'utf8');
  }
  const name = Buffer.from(file, 'utf8');
  hash.update(`${name.length}:`).update(name).update(`${contents.length}:`).update(contents);
}
process.stdout.write(hash.digest('hex') + '\n');
