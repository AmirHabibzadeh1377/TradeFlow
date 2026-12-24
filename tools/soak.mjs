import { randomUUID } from 'node:crypto';
import { appendFileSync, writeFileSync } from 'node:fs';
import { setTimeout as sleep } from 'node:timers/promises';
import assert from 'node:assert/strict';

const [port, output, duration='120', target='100'] = process.argv.slice(2);
const minutes = Number(duration), rate = Number(target), size = rate*60;
assert(/^\d{1,5}$/.test(port) && Number.isInteger(minutes) && minutes>=1 && minutes<=240);
assert(Number.isInteger(rate) && rate>=1 && rate<=200);
const url = 'http://127.0.0.1:'+port+'/api/v1/symbols/ALT/';
async function request(path, actor, data) {
  const headers = {authorization:'Bearer demo-' + actor};
  if (data) Object.assign(headers, {'content-type':'application/json','idempotency-key':data.orderId});
  const response = await fetch(url + path, {headers, method:data?'POST':'GET',
    body:JSON.stringify(data), signal:AbortSignal.timeout(30000)});
  assert.equal(response.status,200);
  return response.json();
}
const ops = () => request('ops','operator');
const run = randomUUID().slice(0,8);
const log = record => appendFileSync(output,JSON.stringify(record)+'\n');
assert.equal((await ops()).seq,0);
writeFileSync(output,'',{flag:'wx'});
// One maker per minute of volume. All rest before the clock starts.
for(let m=0;m<minutes;m++){
  const maker = await request('orders','b',{orderId:run+'m'+m,side:'Sell',kind:'Limit',tif:'GTC',quantity:size,priceTicks:100});
  assert.equal(maker.order.status,'Open');
  assert.equal(maker.commandSeq,m+1);
}
const initial = await ops();
log({run,minutes,rate,utc:new Date().toISOString(),initial});
const clock=()=>performance.now();
const seen = new Uint8Array(minutes*size), all=[], pending=new Set();
const round=x=>Number(x.toFixed(3));
function stats(times){
  times.sort((a,b)=>a-b);
  const p=q=>round(times[Math.ceil(q*times.length)-1]);
  return {p50:p(.5),p95:p(.95),p99:p(.99),max:p(1)};
}
const start=clock();
const dispatch=[], http=[];
let limited=0, peak=0, done=false, completed=0;
const monitor=(async()=>{
  while(!done){
    const {seq,projected,waiting,unsent,timings}=await ops();
    log({ms:Math.round(clock()-start),seq,projected,waiting,unsent,completed,timings,utc:Date.now()});
    await sleep(2000);
  }
})();
async function buy(i,due,times,delays,responses){
  const orderId=run+'t'+i;
  const sent=clock();
  const r=await request('orders','a',{orderId,side:'Buy',kind:'Market',tif:'IOC',quantity:1});
  const end=clock(), ms=end-due;
  delays.push(sent-due);
  responses.push(end-sent);
  assert.equal(r.order.orderId,orderId);
  assert.equal(r.order.status,'Filled');
  assert.equal(r.order.filledQty,1);
  assert.deepEqual(r.executions,[{tradeId:'ALT:'+r.commandSeq+':1',priceTicks:100,quantity:1}]);
  const slot=r.commandSeq-minutes-1;
  assert(Number.isSafeInteger(slot) && seen[slot]===0);
  seen[slot]=1;
  completed++;
  times.push(ms);
  all.push(ms);
}
const reports=[];
for(let m=0;m<minutes;m++){
  const times=[],delays=[],responses=[];
  for(let n=0;n<size;n++){
    const i=m*size+n, due=start+i*1000/rate;
    const delay=due-clock();
    if(delay>0) await sleep(delay);
    if(pending.size>=128){limited++;await Promise.race(pending);}
    const p=buy(i,due,times,delays,responses).finally(()=>pending.delete(p));
    pending.add(p);
    peak=Math.max(peak,pending.size);
  }
  reports.push(Promise.all([...pending]).then(()=>{
    assert.equal(times.length,size);
    dispatch.push(...delays);
    http.push(...responses);
    const record={minute:m+1,...stats(times),dispatch:stats(delays),http:stats(responses),elapsedMs:round(clock()-start),limited,peak};
    log(record);
    console.log(JSON.stringify(record));
  }));
}
await Promise.all(reports);
const elapsedMs=clock()-start;
done=true;
await monitor;
assert(seen.every(x=>x===1));
let final=await ops();
while((final.unsent || final.projected!==final.seq) && clock()-start-elapsedMs<120000){
  await sleep(250);
  final=await ops();
}
const summary={completed,elapsedMs:round(elapsedMs),achieved:round(completed*1000/Math.max(elapsedMs,minutes*60000)),
  ...stats(all),dispatch:stats(dispatch),http:stats(http),limited,peak,final,utc:new Date().toISOString()};
log(summary);
console.log(summary);
assert.equal(final.seq,minutes*(size+1));
assert.equal(final.projected,final.seq);
assert.equal(final.unsent,0);
for(let m=0;m<minutes;m++){
  const maker=await request('orders/'+run+'m'+m,'b');
  assert.equal(maker.order.status,'Filled');
  assert.equal(maker.order.filledQty,size);
  assert.equal(maker.executions.length,size);
  for(const [j,fill] of maker.executions.entries())
    assert.deepEqual(fill,{tradeId:'ALT:'+(minutes+m*size+j+1)+':1',priceTicks:100,quantity:1});
}
log({verifiedMakers:minutes,verifiedFills:completed});
