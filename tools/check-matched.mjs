import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const [port, ...files] = process.argv.slice(2);
assert(/^\d{1,5}$/.test(port) && files.length);
for (const file of files) {
  const {symbol,stages} = JSON.parse(readFileSync(file,'utf8'));
  const get = async (path,actor) => {
    const response = await fetch('http://127.0.0.1:'+port+'/api/v1/symbols/'+symbol+'/'+path,
      {headers:{authorization:'Bearer demo-'+actor},signal:AbortSignal.timeout(30000)});
    assert.equal(response.status,200);
    return response.json();
  };
  const ops = await get('ops','operator');
  const total = stages.reduce((n,s)=>n+s.summary.count,0);
  assert.equal(ops.seq,total+stages.length);
  assert.equal(ops.projected,ops.seq);
  assert.equal(ops.unsent,0);
  for (const {id,summary,before} of stages) {
    const maker = await get('orders/'+id,'b');
    assert.equal(maker.order.status,'Filled');
    assert.equal(maker.order.filledQty,summary.count);
    assert.equal(maker.executions.length,summary.count);
    for(const [i,fill] of maker.executions.entries()) {
      assert.deepEqual(fill,{tradeId:symbol+':'+(before.seq+i+1)+':1',priceTicks:100,quantity:1});
    }
  }
  console.log({symbol,seq:ops.seq,projected:ops.projected,unsent:ops.unsent,verifiedFills:total});
}
