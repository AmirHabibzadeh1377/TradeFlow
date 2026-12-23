import { cpus, platform, release } from 'node:os';
import { execFileSync } from 'node:child_process';
import { mkdirSync, writeFileSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';
import { randomUUID } from 'node:crypto';

const [port='15080', size='500', parallel='8', output='.artifacts/load.json'] = process.argv.slice(2);
const count = Number(size), clients = Number(parallel), warmup = 20;
if (!/^\d{1,5}$/.test(port) || !Number.isInteger(count) || count < 1 || count > 10000 ||
    !Number.isInteger(clients) || clients < 1 || clients > 128) throw Error('Invalid load settings');
const url = 'http://127.0.0.1:' + port + '/api/v1/symbols/ALT';
const git = (...args) => execFileSync('git', args, {encoding:'utf8'}).trim();
const commit = git('rev-parse','HEAD');
const run = randomUUID();
async function ops() {
  const response = await fetch(url+'/ops',{headers:{authorization:'Bearer demo-operator'},signal:AbortSignal.timeout(10000)});
  if (!response.ok) throw Error('Operator status ' + response.status);
  return response.json();
}
const initial = await ops();
if (initial.seq !== 0) throw Error('Use an isolated stack with a fresh ALT book.');
async function post(i) {
  const key = run + '_' + i;
  const body = JSON.stringify({orderId:key,side:'Buy',kind:'Market',tif:'IOC',quantity:1});
  const t = performance.now();
  let status = 0, seq = null, error = null;
  try {
    const response = await fetch(url+'/orders',{method:'POST',signal:AbortSignal.timeout(30000),
      headers:{'content-type':'application/json',authorization:'Bearer demo-a','idempotency-key':key},body});
    status = response.status;
    const receipt = await response.json();
    seq = receipt.commandSeq;
    if (status !== 200 || !Number.isSafeInteger(seq) ||
        (i < 0 ? seq !== -i : seq <= warmup || seq > warmup + count) ||
        receipt.order?.status !== 'Expired' || receipt.order.orderId !== key)
      error = receipt.code || 'UnexpectedReceipt';
  } catch(e) { error = e.name; }
  return {i,status,seq,error,ms:performance.now()-t};
}
for(let i=1;i<=warmup;i++){
  const result = await post(-i);
  if(result.error) throw Error('Warmup failed: '+result.error);
}
const warmed = await ops();
const samples = [], queue = [];
let done=false, next=0;
const start = performance.now();
const monitor = (async()=>{
  while (!done){
    const ms = performance.now()-start;
    try { queue.push({ms,...await ops()}); }
    catch (e) { queue.push({ms,error:e.message}); }
    await sleep(20);
  }
})();
await Promise.all(Array.from({length:clients},async()=>{
  while(next<count) samples.push(await post(next++));
}));
const elapsedMs = performance.now()-start;
done=true;
await monitor;
const atCompletion = await ops();
let final = atCompletion;
const deadline = performance.now()+60000;
while ((final.unsent || final.seq !== final.projected) && performance.now()<deadline) {
  await sleep(250);
  final = await ops();
}
const settledMs = performance.now()-start-elapsedMs;
const ordered = samples.map(r=>r.ms).sort((a,b)=>a-b);
const percentile = p => ordered[Math.ceil(p*count)-1];
const errors = samples.filter(r=>r.error).length;
const summary = {count,clients,warmup,elapsedMs,p50Ms:percentile(.5),p95Ms:percentile(.95),
  p99Ms:percentile(.99),errors,errorRate:errors/count,requestsPerSecond:1000*count/elapsedMs,
  sampledMaxWaiting:Math.max(...queue.map(q=>q.waiting??0)),peakWaiting:final.peakWaiting,
  converged:final.seq===final.projected && !final.unsent};
const report = {commit,run,utc:new Date().toISOString(),host:platform()+' '+release(),cpu:cpus()[0].model,
  client:process.version,runtime:final.runtime,profile:'ALT Buy 1 Market IOC, empty book, unique keys, no retries',
  summary,initial,warmed,atCompletion,settledMs,final,queue,samples};
mkdirSync('.artifacts',{recursive:true});
writeFileSync(output,JSON.stringify(report,null,2)+'\n');
console.log(summary);
if(errors || !summary.converged || final.seq!==count+warmup ||
  new Set(samples.map(s=>s.seq)).size!==count || queue.some(q=>q.error)) process.exitCode=1;
