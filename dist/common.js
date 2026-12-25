const fs = require('node:fs');
const path = require('node:path');
const { createHash } = require('node:crypto');

function verifiedArchive(data        , digest        )          {
  return /^sha256:[a-f0-9]{64}$/.test(digest) && createHash('sha256').update(data).digest('hex') === digest.slice(7);
}

function writableCacheDirectory(directory        )          {
  let probe                    ;
  try {
    fs.mkdirSync(directory, {recursive: true});
    probe = fs.mkdtempSync(path.join(directory, '.bagetter-probe-'));
    fs.rmdirSync(probe);
    return true;
  } catch {
    if (probe) { try { fs.rmdirSync(probe); } catch { /* best effort */ } }
    return false;
  }
}

function saveArchive(file        , archive        )          {
  let temporary                    ;
  try {
    const directory = fs.mkdtempSync(path.join(path.dirname(file), '.bagetter-write-'));
    temporary = directory;
    const staged = path.join(directory, 'archive');
    fs.writeFileSync(staged, archive, {flag: 'wx'});
    fs.renameSync(staged, file);
    return true;
  } catch { return false; }
  finally {
    if (temporary) { try { fs.rmSync(temporary, {recursive: true, force: true}); } catch { /* best effort */ } }
  }
}

function remainingTime(deadline        )         {
  const remaining = deadline - Date.now();
  if (remaining <= 0) throw new Error('BaGetter startup timed out');
  return remaining;
}

function assertLive(pid        , identity        )       {
  if (processIdentity(pid) !== identity) throw new Error('BaGetter exited during startup');
}

function processIdentity(pid        )                     {
  try {
    const stat = fs.readFileSync(`/proc/${pid}/stat`, 'utf8');
    return stat.slice(stat.lastIndexOf(')') + 2).split(' ')[19];
  } catch { return undefined; }
}

function endpoint(value         , pid        )         {
  if (!value || typeof value !== 'object') throw new Error('Invalid endpoint document');
  const data = value                                  ;
  if (data.pid !== pid || typeof data.url !== 'string') throw new Error('Endpoint process mismatch');
  const url = new URL(data.url);
  if (url.protocol !== 'http:' || url.hostname !== '127.0.0.1' || !url.port || url.username || url.password || url.pathname !== '/' || url.search || url.hash) throw new Error('Invalid endpoint URL');
  return url.origin;
}

function removeJob(job        )       {
  const temp = process.env.RUNNER_TEMP;
  if (!temp || path.dirname(path.resolve(job)) !== path.resolve(temp) || !path.basename(job).startsWith('bagetter-job-')) throw new Error('Invalid job directory');
  fs.rmSync(job, {recursive: true, force: true});
}

async function stop(pid        , identity        )                {
  if (!Number.isSafeInteger(pid) || pid <= 1 || !identity) return;
  if (processIdentity(pid) !== identity) return;
  try { process.kill(-pid, 'SIGTERM'); } catch { /* process already exited */ }
  for (let i = 0; i < 50 && processIdentity(pid) === identity; i++) await new Promise(resolve => setTimeout(resolve, 100));
  if (processIdentity(pid) === identity) {
    try { process.kill(-pid, 'SIGKILL'); } catch { /* already exited */ }
  }
}

exports.verifiedArchive = verifiedArchive;
exports.writableCacheDirectory = writableCacheDirectory;
exports.saveArchive = saveArchive;
exports.remainingTime = remainingTime;
exports.assertLive = assertLive;
exports.processIdentity = processIdentity;
exports.endpoint = endpoint;
exports.removeJob = removeJob;
exports.stop = stop;
