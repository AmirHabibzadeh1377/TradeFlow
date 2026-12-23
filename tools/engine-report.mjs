import {readFileSync, writeFileSync} from 'node:fs';
import {execFileSync} from 'node:child_process';

const [input, output] = process.argv.slice(2);
const raw = JSON.parse(readFileSync(input,'utf8'));
const expected = new Map([
  ['RestLimit',0], ['FillOne',1], ['Sweep100',100], ['CancelMiddle10000',10000]
]);
const results = raw.Benchmarks.map(b=>{
  const stats = b.Statistics;
  const meanNs = stats?.Mean;
  const actual = b.Measurements.filter(m=>m.IterationMode==='Workload' && m.IterationStage==='Actual');
  const batch = actual[0]?.Operations;
  if (!expected.has(b.Method) || !(meanNs>0) || b.Memory?.BytesAllocatedPerOperation == null ||
      actual.length !== 30 || !(batch>0) || actual.some(m=>m.Operations!==batch || !(m.Nanoseconds>0)) ||
      !(stats.N>0 && stats.N<=actual.length))
    throw Error('Incomplete or duplicate benchmark: '+b.Method);
  const restingOrders = expected.get(b.Method);
  expected.delete(b.Method);
  return {method:b.Method, restingOrders, meanNs, commandsPerSecond:1e9/meanNs,
    allocatedBytes:b.Memory.BytesAllocatedPerOperation, stdDevNs:stats.StandardDeviation,
    medianNs:stats.Median, margin999Ns:stats.ConfidenceInterval.Margin,
    operationsPerIteration:batch, minIterationMs:Math.min(...actual.map(m=>m.Nanoseconds))/1e6,
    measured:actual.length, retained:stats.N};
});
if(expected.size) throw Error('Missing benchmark cases');
const meta = raw.HostEnvironmentInfo;
const report = {commit:execFileSync('git',['rev-parse','HEAD'],{encoding:'utf8'}).trim(),
  utc:new Date().toISOString(),cpu:meta.ProcessorName,runtime:meta.RuntimeVersion,
  sdk:meta.DotNetCliVersion,benchmarkDotNet:meta.BenchmarkDotNetVersion,results};
writeFileSync(output,JSON.stringify(report,null,2)+'\n');
console.table(results);
