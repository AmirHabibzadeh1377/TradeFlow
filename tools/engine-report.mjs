import {readFileSync, writeFileSync} from 'node:fs';
import {execFileSync} from 'node:child_process';
import {cpus} from 'node:os';

const [input, output] = process.argv.slice(2);
const raw = JSON.parse(readFileSync(input,'utf8'));
const expected = {RestLimit:0,FillOne:1,Sweep100:100,CancelMiddle10000:10000};
const results = raw.Benchmarks.map(b=>{
  const meanNs = b.Statistics?.Mean;
  if (!(meanNs>0) || b.Memory?.BytesAllocatedPerOperation == null || !(b.Method in expected))
    throw Error('Incomplete benchmark: '+b.Method);
  return {method:b.Method, restingOrders:expected[b.Method], meanNs, commandsPerSecond:1e9/meanNs,
    allocatedBytes:b.Memory.BytesAllocatedPerOperation, rawMeasurements:b.Measurements};
});
if(new Set(results.map(r=>r.method)).size!==4) throw Error('Missing benchmark cases');
const meta = raw.HostEnvironmentInfo;
const report = {commit:execFileSync('git',['rev-parse','HEAD'],{encoding:'utf8'}).trim(),
  utc:new Date().toISOString(),cpu:cpus()[0].model,runtime:meta.RuntimeVersion,
  sdk:meta.DotNetSdkVersion,benchmarkDotNet:meta.BenchmarkDotNetCaption,results};
writeFileSync(output,JSON.stringify(report,null,2)+'\n');
console.table(results.map(({rawMeasurements,...values})=>values));
