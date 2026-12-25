const fs = require('node:fs');
const path = require('node:path');
const { stripTypeScriptTypes } = require('node:module');

const output = path.join(__dirname, '..', 'dist');
fs.mkdirSync(output, { recursive: true });
for (const name of ['common', 'main', 'cleanup']) {
  const source = fs.readFileSync(path.join(__dirname, 'src', `${name}.ts`), 'utf8');
  const exported = [...source.matchAll(/^export (?:async )?function (\w+)/gm)].map(match => match[1]);
  let js = stripTypeScriptTypes(source, { mode: 'strip' });
  js = js.replace(/^import \* as (\w+) from '([^']+)';$/gm, "const $1 = require('$2');")
    .replace(/^import \{ ([^}]+) \} from '([^']+)';$/gm, "const { $1 } = require('$2');")
    .replace(/^export (?=(?:async )?function )/gm, '');
  if (/^(?:import|export) /m.test(js)) throw new Error(`Unsupported module syntax in ${name}.ts`);
  js += exported.map(symbol => `\nexports.${symbol} = ${symbol};`).join('') + '\n';
  fs.writeFileSync(path.join(output, `${name}.js`), js);
}
