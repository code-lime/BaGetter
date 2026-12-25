import { removeJob, stop } from './common';

async function cleanup(): Promise<void> {
  const state = process.env.STATE_bagetter;
  if (state) {
    const {pid, identity, job} = JSON.parse(state) as {pid: number; identity: string; job: string};
    if (Number.isSafeInteger(pid) && pid > 1 && typeof identity === 'string') await stop(pid, identity);
    if (typeof job === 'string') removeJob(job);
  }
}
cleanup().catch(error => {
  console.error(`BaGetter cleanup failed: ${String(error)}`);
  process.exitCode = 1;
});
