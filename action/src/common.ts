import * as fs from 'node:fs';
import * as path from 'node:path';
import { createHash } from 'node:crypto';

export function verifiedArchive(data: Buffer, digest: string): boolean {
  return /^sha256:[a-f0-9]{64}$/.test(digest) && createHash('sha256').update(data).digest('hex') === digest.slice(7);
}

export function writableCacheDirectory(directory: string): boolean {
  let probe: string | undefined;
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

export function saveArchive(file: string, archive: Buffer): boolean {
  let temporary: string | undefined;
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

export function remainingTime(deadline: number): number {
  const remaining = deadline - Date.now();
  if (remaining <= 0) throw new Error('BaGetter startup timed out');
  return remaining;
}

export function assertLive(pid: number, identity: string): void {
  if (processIdentity(pid) !== identity) throw new Error('BaGetter exited during startup');
}

export function processIdentity(pid: number): string | undefined {
  try {
    const stat = fs.readFileSync(`/proc/${pid}/stat`, 'utf8');
    return stat.slice(stat.lastIndexOf(')') + 2).split(' ')[19];
  } catch { return undefined; }
}

export function endpoint(value: unknown, pid: number): string {
  if (!value || typeof value !== 'object') throw new Error('Invalid endpoint document');
  const data = value as {url?: unknown; pid?: unknown};
  if (data.pid !== pid || typeof data.url !== 'string') throw new Error('Endpoint process mismatch');
  const url = new URL(data.url);
  if (url.protocol !== 'http:' || url.hostname !== '127.0.0.1' || !url.port || url.username || url.password || url.pathname !== '/' || url.search || url.hash) throw new Error('Invalid endpoint URL');
  return url.origin;
}

export function removeJob(job: string): void {
  const temp = process.env.RUNNER_TEMP;
  if (!temp || path.dirname(path.resolve(job)) !== path.resolve(temp) || !path.basename(job).startsWith('bagetter-job-')) throw new Error('Invalid job directory');
  fs.rmSync(job, {recursive: true, force: true});
}

export async function stop(pid: number, identity: string): Promise<void> {
  if (!Number.isSafeInteger(pid) || pid <= 1 || !identity) return;
  if (processIdentity(pid) !== identity) return;
  try { process.kill(-pid, 'SIGTERM'); } catch { /* process already exited */ }
  for (let i = 0; i < 50 && processIdentity(pid) === identity; i++) await new Promise(resolve => setTimeout(resolve, 100));
  if (processIdentity(pid) === identity) {
    try { process.kill(-pid, 'SIGKILL'); } catch { /* already exited */ }
  }
}
