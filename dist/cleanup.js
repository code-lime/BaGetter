const { removeJob, stop } = require('./common');

async function cleanup()                {
  const state = process.env.STATE_bagetter;
  if (state) {
    const {pid, identity, job} = JSON.parse(state)                                                ;
    if (Number.isSafeInteger(pid) && pid > 1 && typeof identity === 'string') await stop(pid, identity);
    if (typeof job === 'string') removeJob(job);
  }
}
cleanup().catch(error => {
  console.error(`BaGetter cleanup failed: ${String(error)}`);
  process.exitCode = 1;
});

