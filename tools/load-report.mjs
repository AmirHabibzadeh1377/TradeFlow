import {readFileSync} from 'node:fs';
import assert from 'node:assert/strict';

const files = process.argv.slice(2);
if (!files.length) throw Error('Provide one or more profiled API reports');
const rows = files.map(file => {
  const {commit,summary:s,warmed,atCompletion:end,final,samples,queue,settledMs} =
    JSON.parse(readFileSync(file, 'utf8'));
  const ms = samples.map(x=>x.ms).sort((a,b)=>a-b);
  assert.equal(samples.length, s.count);
  assert.equal(new Set(samples.map(x=>x.seq)).size, s.count);
  assert(samples.every(x=>x.status===200 && !x.error && x.ms>0 && Number.isSafeInteger(x.seq)
    && x.seq>s.warmup && x.seq<=s.count+s.warmup));
  for (const p of [50,95,99]) assert.equal(s['p'+p+'Ms'], ms[Math.ceil(p*s.count/100)-1]);
  assert.equal(s.requestsPerSecond,1000*s.count/s.elapsedMs);
  assert.equal(warmed.seq, s.warmup);
  assert.equal(end.seq, s.warmup+s.count);
  assert.equal(final.seq, end.seq);
  assert.equal(final.projected, end.seq);
  assert.equal(final.unsent,0);
  assert(queue.length && queue.every(q=>!q.error));
  const delta = k => end.timings[k]-warmed.timings[k];
  assert.equal(delta('commits'), s.count);
  const fields = ['lookup','prepare','encode','begin','execute','commit'];
  const phases = Object.fromEntries(fields.map(k=>{
    const value = delta(k+'Ms');
    assert(Number.isFinite(value) && value>=0);
    return [k,+value.toFixed(2)];
  }));
  return {file,revision:commit.slice(0,7),rps:+s.requestsPerSecond.toFixed(2),
    elapsed:+s.elapsedMs.toFixed(2),...phases,settled:+settledMs.toFixed(2)};
});
console.table(rows);
