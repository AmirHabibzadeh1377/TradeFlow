import {test, expect, Page} from '@playwright/test';
import {spawn, execFileSync, ChildProcess} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {once} from 'node:events';
import path from 'node:path';

const api = path.resolve('../src/TradeFlow.Api');
const db = 'TradeFlowTest_' + randomUUID().replaceAll('-','');
const server = '(localdb)\\MSSQLLocalDB';
const docker = process.env.TF_E2E_DOCKER === '1';
const base = docker ? process.env.TRADEFLOW_TEST_SERVER : 'Server='+server+';Integrated Security=true;Encrypt=false';
if (!base) throw Error('TRADEFLOW_TEST_SERVER is required for Docker tests');
const sql = (query:string) => docker
  ? execFileSync('docker',['compose','-f','compose.yaml','-f','compose.stack.yaml','exec','-T','sql','sh','-c',
      'export SQLCMDPASSWORD="$MSSQL_SA_PASSWORD"; exec /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -b'],
      {input:query+'\nGO\n',cwd:path.resolve('..'),windowsHide:true})
  : execFileSync('sqlcmd',['-S',server,'-E','-b','-Q',query],{windowsHide:true});
let proc:ChildProcess;
let url = '';
let created = false;

async function start(){
  const port = url ? new URL(url).port : '0';
  proc = spawn('dotnet',['bin/Release/net10.0/TradeFlow.Api.dll','--Port='+port,
    '--Live:Prefix='+db],
    {cwd:api,windowsHide:true,env:{...process.env,ConnectionStrings__TradeFlow:base+';Database='+db}});
  await new Promise<void>((resolve,reject)=>{
    const timer=setTimeout(()=>reject(Error('API startup timeout')),20000);
    proc.stderr?.on('data',data=>console.error(data.toString()));
    proc.once('exit',()=>{clearTimeout(timer);reject(Error('API exited'));});
    proc.stdout?.on('data',data=>{
      const match = data.toString().match(/Now listening on: (http:\/\/127\.0\.0\.1:\d+)/);
      if(match){url=match[1];clearTimeout(timer);resolve();}
    });
  });
}
async function stop(){
  if(proc && proc.exitCode===null && !proc.signalCode){
    const exit=once(proc,'exit');
    proc.kill();
    await exit;
  }
}
test.beforeAll(async()=>{
  sql('CREATE DATABASE ['+db+']');
  created=true;
  await start();
});
test.afterAll(async()=>{
  await stop();
  if(created) sql('DROP DATABASE ['+db+']');
  for(const s of ['DEMO','ALT']) execFileSync('docker',['compose','exec','-T','rabbitmq','rabbitmqctl','delete_queue',db+'.market.v1.'+s],
    {cwd:path.resolve('..'),windowsHide:true});
});
const connected = (p:Page) => expect(p.locator('.status')).toHaveText('متصل');
async function open(p:Page, actor:string, symbol='DEMO'){
  await p.goto(url);
  await connected(p);
  if(symbol!=='DEMO') await p.getByLabel('نماد بازار').selectOption(symbol);
  await p.getByLabel('حساب آزمایشی').selectOption(actor);
  await connected(p);
}
async function place(p:Page,side:string,qty:number,price?:number){
  await p.getByRole('button',{name:side,exact:true}).click();
  if(price!==undefined){
    await p.getByRole('button',{name:/Limit/}).click();
    await p.getByLabel('قیمت',{exact:true}).fill(String(price));
  } else {
    await p.getByRole('button',{name:/Market/}).click();
    await expect(p.getByLabel('قیمت',{exact:true})).toHaveCount(0);
    await expect(p.getByLabel('اعتبار سفارش')).toBeDisabled();
    await expect(p.getByLabel('اعتبار سفارش')).toHaveValue('IOC');
  }
  await p.getByLabel('تعداد',{exact:true}).fill(String(qty));
  await p.locator('.submit').click();
  await expect(p.locator('.feedback')).toContainText('ثبت شد');
}
test.describe.configure({mode:'serial'});
test('two traders, public observer, partial fill, cancel, restart and reconnect',async({browser,page:a},info)=>{
  const b=await browser.newPage(), watcher=await browser.newPage();
  await open(a,'a');
  await open(b,'b');
  await open(watcher,'');
  await expect(watcher.locator('.ticket,.history')).toHaveCount(0);
  await expect(a.locator('html')).toHaveAttribute('dir','rtl');
  await a.screenshot({path:info.outputPath('empty.png'),fullPage:true});
  await place(a,'فروش',5,100);
  await expect(b.locator('.ask .level')).toContainText('100');
  await place(b,'خرید',3);
  await expect(a.locator('tbody')).toContainText('اجرای جزئی');
  await expect(watcher.locator('.ask .level bdi').last()).toHaveText('2');
  await expect(b.locator('tbody')).toContainText('تکمیل شده');
  await a.locator('.details').click();
  await expect(a.locator('.extra')).toContainText('DEMO:2:1');
  await a.locator('.cancel').click();
  await expect(a.locator('tbody')).toContainText('لغو کاربر');
  await expect(b.locator('.ask .level')).toHaveCount(0);
  await stop();
  await expect(a.locator('.status')).toContainText('قدیمی');
  await expect(a.locator('.submit')).toBeDisabled();
  await start();
  await connected(a);
  await connected(b);
  await place(a,'فروش',4,101);
  await expect(b.locator('.ask .level')).toContainText('101');
  await expect(a.locator('.sequence')).toContainText('#4');
  await b.close(); await watcher.close();
});

test('lost receipt survives reload with identical key and body',async({page})=>{
  await open(page,'c','ALT');
  const sent:{body:string|null,key:string}[]=[];
  await page.route('**/ALT/orders',async route=>{
    const req=route.request();
    sent.push({body:req.postData(),key:req.headers()['idempotency-key']});
    const result=await route.fetch();
    if(sent.length===1) await route.abort();
    else await route.fulfill({response:result});
  });
  await page.getByLabel('قیمت',{exact:true}).fill('90');
  await page.getByLabel('تعداد',{exact:true}).fill('3');
  await page.locator('.submit').click();
  await expect(page.locator('.retry')).toBeVisible();
  await page.reload();
  await connected(page);
  await page.getByText('تلاش مجدد').click();
  await expect(page.locator('.feedback')).toContainText('ثبت شد');
  expect(sent).toHaveLength(2);
  expect(sent[0]).toEqual(sent[1]);
  await expect(page.locator('tbody tr')).toHaveCount(1);
  await expect(page.locator('.sequence')).toContainText('#1');
});

test('mobile layout, FIFO sweep and private order detail',async({page, browser},info)=>{
  await page.setViewportSize({width:390,height:844});
  await open(page,'d');
  const maker=await browser.newPage();
  await open(maker,'a');
  await place(maker,'فروش',5,100);
  await place(maker,'فروش',4,100);
  await place(maker,'فروش',6,102);
  await expect(page.locator('.ask .level')).toHaveCount(3);
  await place(page,'خرید',12,102);
  await expect(page.locator('tbody')).toContainText('100.25');
  await expect(page.locator('.tape .triple')).toHaveCount(4);
  await expect(page.locator('.ask .level').first()).toContainText('101');
  await page.locator('.details').click();
  await expect(page.locator('.extra div')).toHaveCount(3);
  await expect(page.locator('.extra')).toContainText('DEMO:8:3');
  for(const width of [390,320,768,1024,1440]){
    await page.setViewportSize({width,height:844});
    expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    if(width<780){
      const y=async(s:string)=>(await page.locator(s).boundingBox())!.y;
      expect(await y('.summary')).toBeLessThan(await y('.ticket'));
      expect(await y('.ticket')).toBeLessThan(await y('.depth'));
      expect(await y('.depth')).toBeLessThan(await y('.history'));
    }
    if(width===390 || width===1440) await page.screenshot({path:info.outputPath('view-'+width+'.png'),fullPage:true});
  }
  await maker.close();
});

test('validation, IOC expiry, self-trade prevention and role isolation',async({page},info)=>{
  await open(page,'a');
  const price = page.getByLabel('قیمت',{exact:true});
  await price.fill('100.5');
  await page.getByLabel('تعداد',{exact:true}).fill('2');
  await expect(page.getByRole('alert')).toContainText('صحیح');
  await expect(page.locator('.submit')).toBeDisabled();
  await price.fill('95');
  await page.getByLabel('اعتبار سفارش').selectOption('IOC');
  await page.locator('.submit').click();
  await expect(page.locator('tbody')).toContainText('انقضای فوری');
  await place(page,'خرید',2,101);
  await expect(page.locator('tbody')).toContainText('جلوگیری از معامله با خود');
  await place(page,'خرید',7,99);
  await place(page,'خرید',4,98);
  await place(page,'خرید',8,96);
  await expect(page.locator('.bid .level')).toHaveCount(3);
  await page.getByRole('button',{name:'باز',exact:true}).click();
  await expect(page.locator('tbody')).not.toContainText('انقضای فوری');
  await expect(page.locator('.summary .spread strong')).toHaveText('2');
  await page.screenshot({path:info.outputPath('dashboard.png'),fullPage:true});
  await page.getByLabel('حساب آزمایشی').selectOption('b');
  await connected(page);
  await expect(page.locator('tbody')).not.toContainText('جلوگیری از معامله با خود');
  await expect(page.locator('tbody tr')).toHaveCount(1);
  await page.getByLabel('حساب آزمایشی').selectOption('');
  await expect(page.locator('.ticket,.history')).toHaveCount(0);
});

test('definitive session limit releases the form',async({page})=>{
  await open(page,'a');
  await page.route('**/DEMO/orders', route => route.fulfill({status:503,json:{code:'SessionLimit'}}));
  await page.getByLabel('قیمت',{exact:true}).fill('100');
  await page.getByLabel('تعداد',{exact:true}).fill('2');
  await page.locator('.submit').click();
  await expect(page.locator('.feedback')).toContainText('ظرفیت');
  await expect(page.getByLabel('نماد بازار')).toBeEnabled();
  await expect(page.locator('.submit')).toBeEnabled();
});
