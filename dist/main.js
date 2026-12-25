const fs = require('node:fs');
const path = require('node:path');
const os = require('node:os');
const { createHash } = require('node:crypto');
const { execFileSync, spawn } = require('node:child_process');
const { assertLive, endpoint, processIdentity, remainingTime, removeJob, saveArchive, stop, verifiedArchive, writableCacheDirectory } = require('./common');

const input = (name        )         => (process.env[`INPUT_${name.replace(/ /g, '_').toUpperCase()}`] ?? '').trim();
const hash = (data                 )         => createHash('sha256').update(data).digest('hex');
const sleep = (ms        ) => new Promise(resolve => setTimeout(resolve, ms));
const commandEscape = (s        ) => s.replace(/%/g, '%25').replace(/\r/g, '%0D').replace(/\n/g, '%0A');
const append = (file                    , text        ) => { if (!file) throw new Error('Missing GitHub command file'); fs.appendFileSync(file, text); };
const boolean = (s        , name        ) => { if (s !== 'true' && s !== 'false') throw new Error(`${name} must be true or false`); return s === 'true'; };

async function main()                {
  if (process.platform !== 'linux' || process.arch !== 'x64') throw new Error('BaGetter requires Linux x64');
  const owner = input('owner'), repository = input('repository'), token = input('token'), apiKey = input('api-key') || 'github-actions';
  if (!owner || !repository || !token) throw new Error('owner, repository and token are required');
  if (/[\r\n]/.test(apiKey)) throw new Error('api-key must be a single line');
  console.log(`::add-mask::${commandEscape(apiKey)}`);
  console.log(`::add-mask::${commandEscape(token)}`);
  const useCache = boolean(input('cache') || 'true', 'cache');
  const readOnly = boolean(input('read-only') || 'false', 'read-only');
  const timeout = Number(input('startup-timeout') || '180');
  if (!Number.isFinite(timeout) || timeout <= 0) throw new Error('startup-timeout must be a positive number of seconds');
  const deadline = Date.now() + timeout * 1000;
  const remaining = () => remainingTime(deadline);
  const temp = process.env.RUNNER_TEMP;
  if (!temp) throw new Error('RUNNER_TEMP is required');
  const job = fs.mkdtempSync(path.join(temp, 'bagetter-job-'));
  let pid = 0, identity = '', success = false;
  let logTimer                            ;
  try {
    const key = execFileSync(process.execPath, [path.resolve(__dirname, '../action/build-key.cjs')], {encoding: 'utf8', timeout: remaining()}).trim();
    if (!/^[a-f0-9]{64}$/.test(key)) throw new Error('Invalid build key');
    const response = await fetch(`https://api.github.com/repos/code-lime/BaGetter/releases/tags/ci-v1-${key}`, {headers: {'User-Agent': 'BaGetter-Action', Accept: 'application/vnd.github+json'}, signal: AbortSignal.timeout(remaining())});
    if (!response.ok) throw new Error(`Release lookup failed: ${response.status}`);
    const release = await response.json()                                                                                  ;
    const asset = release.assets?.find(a => a.name === 'bagetter-linux-x64.tar.gz');
    if (!asset || !/^sha256:[a-f0-9]{64}$/.test(asset.digest)) throw new Error('Release asset or SHA-256 digest missing');
    const cache = useCache ? path.resolve(input('cache-directory') || path.join(os.homedir(), '.cache', 'bagetter-action')) : '';
    const candidateBinaryDir = cache && path.join(cache, 'binaries');
    const binaryDir = candidateBinaryDir && writableCacheDirectory(candidateBinaryDir) ? candidateBinaryDir : '';
    if (cache && !binaryDir) console.warn('BaGetter binary cache is unavailable; continuing without it');
    const cached = binaryDir && path.join(binaryDir, `${key}.tar.gz`);
    let archive                    ;
    if (cached) { try { const data = fs.readFileSync(cached); if (verifiedArchive(data, asset.digest)) archive = data; } catch { /* cache miss */ } }
    if (!archive) {
      const download = await fetch(asset.browser_download_url, {headers: {'User-Agent': 'BaGetter-Action'}, signal: AbortSignal.timeout(remaining())});
      if (!download.ok) throw new Error(`Release download failed: ${download.status}`);
      archive = Buffer.from(await download.arrayBuffer());
      if (!verifiedArchive(archive, asset.digest)) throw new Error('Release SHA-256 mismatch');
      if (cached && !saveArchive(cached, archive)) console.warn('Unable to write BaGetter binary cache; continuing without it');
    }
    let cachedNames           = [];
    if (binaryDir) { try { cachedNames = fs.readdirSync(binaryDir); } catch { /* cache is optional */ } }
    for (const name of cachedNames) {
      if (!/^[a-f0-9]{64}\.tar\.gz$/.test(name) || name === `${key}.tar.gz`) continue;
      const old = path.join(binaryDir, name);
      try { if (Date.now() - fs.statSync(old).mtimeMs > 30 * 86400000) fs.unlinkSync(old); } catch { /* concurrent cache maintenance */ }
    }
    const archivePath = path.join(job, 'release.tar.gz');
    fs.writeFileSync(archivePath, archive);
    execFileSync('tar', ['-xzf', archivePath, '-C', job], {timeout: remaining()});
    const env                    = {
      PATH: process.env.PATH || '/usr/bin:/bin', HOME: job, LANG: process.env.LANG || 'C.UTF-8',
      ASPNETCORE_URLS: 'http://127.0.0.1:0', BaGetter__EndpointFile: path.join(job, 'endpoint.json'), BaGetter__JobDirectory: job,
      ApiKey: apiKey, IsReadOnlyMode: String(readOnly), Database__Type: 'Sqlite', Search__Type: 'Database', Storage__Type: 'GitHub',
      Storage__Owner: owner, Storage__Repository: repository, Storage__Token: token, Storage__Branch: input('branch'),
      Storage__RootPath: input('root-path')
    };
    if (cache) {
      const feedCache = path.join(cache, 'feeds', hash(JSON.stringify([owner, repository, input('branch'), input('root-path'), 'v1'])));
      if (writableCacheDirectory(feedCache)) env.BaGetter__FeedCacheDirectory = feedCache;
      else console.warn('BaGetter feed cache is unavailable; continuing without it');
    }
    const logPath = path.join(job, 'startup.log');
    const log = fs.openSync(logPath, 'w');
    const child = spawn(path.join(job, 'BaGetter'), [], {cwd: job, env, detached: true, stdio: ['ignore', log, log]});
    child.on('error', () => { /* handled through missing pid or process identity */ });
    fs.closeSync(log);
    child.unref();
    if (!child.pid) throw new Error('Unable to start BaGetter');
    pid = child.pid;
    identity = processIdentity(pid) || '';
    if (!identity) throw new Error('Unable to identify BaGetter process');
    append(process.env.GITHUB_STATE, `bagetter=${JSON.stringify({pid, identity, job})}\n`);
    let offset = 0, base = '';
    const forwardLogs = () => {
      try {
        const logs = fs.readFileSync(logPath);
        if (logs.length > offset) { process.stdout.write(logs.subarray(offset).toString()); offset = logs.length; }
      } catch { /* cleanup may have removed the log */ }
    };
    logTimer = setInterval(forwardLogs, 250);
    while (true) {
      remaining();
      forwardLogs();
      assertLive(pid, identity);
      try { base = endpoint(JSON.parse(fs.readFileSync(path.join(job, 'endpoint.json'), 'utf8')), pid); }
      catch (error) { if (fs.existsSync(path.join(job, 'endpoint.json'))) throw error; }
      if (base) {
        try {
          const health = await fetch(`${base}/health`, {signal: AbortSignal.timeout(remaining())});
          if (health.status === 200) {
            const v3 = await fetch(`${base}/v3/index.json`, {signal: AbortSignal.timeout(Math.min(remaining(), 1000))});
            if (v3.status === 200) break;
          }
        } catch { /* wait for readiness */ }
      }
      await sleep(Math.min(250, remaining()));
    }
    append(process.env.GITHUB_OUTPUT, `source-url=${base}/v3/index.json\napi-key=${apiKey}\n`);
    forwardLogs();
    success = true;
    console.log(`BaGetter is ready at ${base}/v3/index.json`);
  } finally {
    if (logTimer) clearInterval(logTimer);
    if (!success) { if (pid && identity) await stop(pid, identity); removeJob(job); }
  }
}

main().catch(error => { console.error(`::error::${commandEscape(String(error))}`); process.exitCode = 1; });

