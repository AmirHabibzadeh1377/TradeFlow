import { randomUUID } from 'node:crypto';
import { writeFileSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';
import assert from 'node:assert/strict';

const [port, symbol, output, ...steps] = process.argv.slice(2);
assert(/^\d{1,5}$/.test(port) && ['ALT','DEMO'].includes(symbol) && steps.length);
const url = 'http://127.0.0.1:' + port + '/api/v1/symbols/' + symbol;
async function request(path, actor, data) {
  const headers = {authorization:'Bearer demo-' + actor};
  if (data) Object.assign(headers, {'content-type':'application/json','idempotency-key':data.orderId});
  const response = await fetch(url + '/' + path, {headers, method:data?'POST':'GET',
    body:JSON.stringify(data), signal:AbortSignal.timeout(30000)}).catch(cause => {
    throw new Error(path + ' ' + (data?.orderId ?? actor), {cause});
  });
  const result = await response.json();
  if (!response.ok) throw Error(response.status + ' ' + result.code);
  return result;
}
const ops = () => request('ops','operator');
const plan = steps.map(step => {
  const [rate, seconds] = step.split('x').map(Number);
  assert(Number.isInteger(rate) && rate>0 && rate<=200 && Number.isInteger(seconds) && seconds>0);
  return {rate,seconds};
});
assert(plan.reduce((n,s)=>n+s.rate*s.seconds,0)<99000);
const report = {symbol, utc:new Date().toISOString(), stages:[]};
assert.equal((await ops()).seq,0);
const now = () => performance.now();
for (const {rate,seconds} of plan) {
  const id = randomUUID(), count = rate*seconds;
  const maker = await request('orders','b',{orderId:id,side:'Sell',kind:'Limit',tif:'GTC',quantity:count,priceTicks:100});
  assert.equal(maker.order.status,'Open');
  const before = await ops(), start = now(), pending = new Set(), seen = new Set(), samples = [], queue = [];
  let limited = 0, peak = 0, done = false;
  const monitor = (async()=>{
    while(!done) {
      const {seq,waiting,unsent,projected} = await ops();
      queue.push({ms:Math.round(now()-start),seq,waiting,unsent,lag:seq-projected});
      await sleep(500);
    }
  })();
  async function buy(i,due) {
    const orderId = id+'_'+i;
    const r = await request('orders','a',{orderId,side:'Buy',kind:'Market',tif:'IOC',quantity:1});
    const ms = now()-due;
    assert.equal(r.order.orderId,orderId);
    assert.equal(r.order.status,'Filled');
    assert.equal(r.order.filledQty,1);
    assert.deepEqual(r.executions,[{tradeId:symbol+':'+r.commandSeq+':1',priceTicks:100,quantity:1}]);
    assert(Number.isSafeInteger(r.commandSeq) && r.commandSeq>before.seq && r.commandSeq<=before.seq+count);
    seen.add(r.commandSeq);
    samples.push({i,ms});
  }
  for(let i=0;i<count;i++) {
    if(i && i%(rate*60)===0) console.log({minute:i/(rate*60),filled:seen.size,limited,latest:queue.at(-1)});
    const due = start+i*1000/rate;
    const delay = due-now();
    if(delay>0) await sleep(delay);
    if(pending.size>=128){ limited++; await Promise.race(pending); }
    const p = buy(i,due).finally(()=>pending.delete(p));
    pending.add(p);
    peak = Math.max(peak,pending.size);
  }
  await Promise.all(pending);
  const elapsed = now()-start;
  done = true;
  await monitor;
  let after = await ops();
  while ((after.unsent || after.seq!==after.projected) && now()-start-elapsed<60000) {
    await sleep(200);
    after = await ops();
  }
  assert.equal(seen.size,count);
  assert.equal(after.seq,before.seq+count);
  assert.equal(after.seq,after.projected);
  assert.equal(after.unsent,0);
  const sell = await request('orders/'+id,'b');
  assert.equal(sell.order.status,'Filled');
  assert.equal(sell.order.filledQty,count);
  assert.equal(sell.executions.length,count);
  const round = x=>Number(x.toFixed(2));
  function stats(list) {
    const times = list.map(s=>s.ms).sort((a,b)=>a-b);
    const pct = p=>round(times[Math.ceil(times.length*p)-1]);
    return {p50:pct(.5),p95:pct(.95),p99:pct(.99),max:pct(1)};
  }
  const summary = {rate,seconds,count,achieved:round(count*1000/Math.max(elapsed,seconds*1000)),
    ...stats(samples),limited,peak,waiting:Math.max(...queue.map(q=>q.waiting)),lag:Math.max(...queue.map(q=>q.lag))};
  const minutes = Array.from({length:Math.ceil(seconds/60)},(_,m)=>
    stats(samples.filter(s=>Math.floor(s.i/rate/60)===m)));
  report.stages.push({id,summary,minutes,before,after,queue});
  writeFileSync(output,JSON.stringify(report,null,2)+'\n');
  console.log(summary);
}
