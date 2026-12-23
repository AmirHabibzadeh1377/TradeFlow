import { bootstrapApplication } from '@angular/platform-browser';
import { Component, computed, signal, OnDestroy } from '@angular/core';
import { DecimalPipe } from '@angular/common';
import { FormsModule } from '@angular/forms';
import { HubConnection, HubConnectionBuilder, LogLevel } from '@microsoft/signalr';
import { marketFeed } from '../../client/market-feed.mjs';
import { Entry, Frame, Kind, Level, Side, Submission, errors, statuses } from './models';

const empty = (symbol:string):Frame => ({ symbol, seq:0, bids:[], asks:[], trades:[] });
const hub = (path:string, token = '') => new HubConnectionBuilder()
  .withUrl('/hubs/' + path, {accessTokenFactory: () => token})
  .configureLogging(LogLevel.Error)
  .withAutomaticReconnect({nextRetryDelayInMilliseconds: ctx => Math.min(5000, 500 + ctx.previousRetryCount * 750)})
  .build();

@Component({
  selector:'trade-root', imports:[FormsModule, DecimalPipe],
  templateUrl:'./app.html'
})
class Dashboard implements OnDestroy {
  readonly statuses = statuses;
  readonly actors = ['a','b','c','d'];
  symbol = sessionStorage.getItem('tf-symbol') || 'DEMO';
  actor = sessionStorage.getItem('tf-actor') ?? 'a';
  frame = signal<Frame>(empty(this.symbol));
  rows = signal<Entry[]>([]);
  marketOnline = signal(false);
  personalOnline = signal(false);
  ready = signal(false);
  busy = signal(false);
  pending = signal<Submission|null>(null);
  message = signal('');
  failed = signal(false);
  private feed?: ReturnType<typeof marketFeed>;
  private ordersHub?: HubConnection;
  private epoch = 0;
  private revision = 0;
  private timer?: number;
  private more = 25;
  canLoad = signal(false);
  selected = signal('');
  side:Side = 'Buy';
  kind:Kind = 'Limit';
  tif = 'GTC';
  price:number|null = null;
  quantity:number|null = null;
  onlyOpen = signal(false);
  visible = computed(() => this.rows().filter(e => !this.onlyOpen() || e.order.leavesQty > 0));
  bestBid = computed(() => this.frame().bids[0]?.priceTicks ?? null);
  bestAsk = computed(() => this.frame().asks[0]?.priceTicks ?? null);
  spread = computed(() => this.bestBid() && this.bestAsk() ? this.bestAsk()! - this.bestBid()! : null);
  last = computed(() => this.frame().trades[0]?.priceTicks ?? null);
  scale = computed(() => Math.max(1,...this.frame().asks.concat(this.frame().bids).map(l => l.quantity)));
  bidPercent = computed(() => {
    const total = (list:Level[]) => list.reduce((sum,l) => sum+l.quantity,0);
    const b = total(this.frame().bids), a = total(this.frame().asks);
    return a+b ? Math.round(100*b/(a+b)) : null;
  });
  get connected() { return this.marketOnline() && (!this.actor || this.personalOnline()); }
  get path() { return '/api/v1/symbols/' + this.symbol; }
  get storageKey() { return 'tf-pending:' + this.actor + ':' + this.symbol; }
  get auth() { return {Authorization:'Bearer demo-' + this.actor}; }
  get validation() {
    const bad = (n:number|null,max:number) => n !== null && (!Number.isInteger(n) || n < 1 || n > max);
    if (this.kind === 'Limit' && bad(this.price,1_000_000_000)) return 'قیمت باید عدد صحیح بین 1 و 1,000,000,000 باشد.';
    if (bad(this.quantity,1_000_000)) return 'تعداد باید عدد صحیح بین 1 و 1,000,000 باشد.';
    return '';
  }
  get valid() {
    return !this.validation && this.quantity !== null && (this.kind === 'Market' || this.price !== null);
  }

  constructor() { this.connect(); }

  change(symbol:string, actor:string) {
    if (this.busy() || this.pending()) return;
    this.actor = actor;
    this.symbol = symbol;
    sessionStorage.setItem('tf-symbol',symbol);
    sessionStorage.setItem('tf-actor',actor);
    this.price = this.quantity = null;
    this.message.set('');
    this.onlyOpen.set(false);
    this.more = 25;
    this.selected.set('');
    this.canLoad.set(false);
    this.rows.set([]);
    this.frame.set(empty(symbol));
    this.ready.set(false);
    this.connect();
  }

  private disconnect() {
    this.epoch++;
    clearTimeout(this.timer);
    void this.feed?.stop();
    void this.ordersHub?.stop();
    this.marketOnline.set(false);
    this.personalOnline.set(false);
  }
  ngOnDestroy() { this.disconnect(); }

  connect() {
    this.disconnect();
    const id = this.epoch;
    const saved = sessionStorage.getItem(this.storageKey);
    this.pending.set(saved ? JSON.parse(saved) : null);
    const retry = () => {
      if (id !== this.epoch) return;
      clearTimeout(this.timer);
      this.timer = window.setTimeout(() => this.connect(),2500);
    };
    const market = hub('market');
    market.onclose(retry);
    this.feed = marketFeed(market,this.symbol,async symbol => {
      const response = await fetch('/api/v1/symbols/' + symbol + '/snapshot',{signal:AbortSignal.timeout(8000)});
      if (!response.ok) throw Error('Snapshot unavailable');
      return response.json();
    }, frame => {
      if (id !== this.epoch) return;
      this.frame.set(frame);
      this.ready.set(true);
      this.marketOnline.set(true);
    }, () => { if (id === this.epoch) this.marketOnline.set(false); });
    void this.feed.start().catch(retry);
    if (!this.actor) return;
    const orders = this.ordersHub = hub('orders','demo-' + this.actor);
    orders.on('OrderUpdated', update => {
      if (id === this.epoch && update.symbol === this.symbol) void this.refresh();
    });
    orders.onreconnecting(() => { if (id === this.epoch) this.personalOnline.set(false); });
    const resume = () => { if (id === this.epoch) void this.refresh(); };
    orders.onreconnected(resume);
    orders.onclose(() => {
      if (id === this.epoch) this.personalOnline.set(false);
      retry();
    });
    void orders.start().then(resume).catch(retry);
  }

  async refresh() {
    if (!this.actor) return;
    const id = this.epoch, rev = ++this.revision;
    try {
      const data:Entry[] = [];
      while (data.length < this.more) {
        const size = Math.min(100,this.more-data.length);
        const cursor = data.length ? '&beforeSeq=' + data[data.length-1].acceptedSeq : '';
        const r = await fetch(this.path + '/orders?limit=' + size + cursor,
          {headers:this.auth,signal:AbortSignal.timeout(8000)});
        if (!r.ok) throw Error('Orders unavailable');
        const page:Entry[] = await r.json();
        if (id !== this.epoch || rev !== this.revision) return;
        data.push(...page);
        if (page.length < size) break;
      }
      this.rows.set(data);
      this.canLoad.set(data.length === this.more);
      this.personalOnline.set(this.ordersHub?.state === 'Connected');
    } catch {
      if (id === this.epoch && rev === this.revision) {
        this.personalOnline.set(false);
        window.setTimeout(() => { if (id === this.epoch && rev === this.revision) void this.refresh(); },2500);
      }
    }
  }
  loadMore() { this.more += 25; void this.refresh(); }
  setKind(kind:Kind) { this.kind = kind; this.tif = kind === 'Market' ? 'IOC' : 'GTC'; }
  pick(level:Level) {
    if (!this.actor || this.pending() || this.busy()) return;
    if (this.kind !== 'Limit') this.setKind('Limit');
    this.price = level.priceTicks;
  }

  submit() {
    if (!this.valid || !this.connected || this.pending() || this.busy() || !this.actor) return;
    const body = JSON.stringify({orderId:'T-' + crypto.randomUUID().replaceAll('-','').slice(0,16),
      side:this.side, kind:this.kind, tif:this.tif, quantity:this.quantity,
      ...(this.kind === 'Limit' ? {priceTicks:this.price} : {})});
    void this.send({key:crypto.randomUUID(),body});
  }
  cancel(id:string) {
    if (this.connected && !this.pending() && !this.busy()) void this.send({key:crypto.randomUUID(),cancel:id});
  }
  async send(command:Submission) {
    if (this.busy()) return;
    this.busy.set(true);
    this.message.set('');
    this.pending.set(command);
    try {
      sessionStorage.setItem(this.storageKey,JSON.stringify(command));
      const response = await fetch(this.path + '/orders' + (command.cancel ? '/' + command.cancel + '/cancel' : ''),{
        method:'POST', body:command.body, signal:AbortSignal.timeout(10000),
        headers:{...this.auth,'Idempotency-Key':command.key,'Content-Type':'application/json'}
      });
      const result = await response.json();
      // SessionLimit is returned only after looking up this key in durable storage.
      if ((response.status >= 500 && !(response.status === 503 && result.code === 'SessionLimit')) || (response.ok && !result.order)) throw Error('Missing receipt');
      this.failed.set(!response.ok);
      this.message.set(response.ok ? (command.cancel ? 'مانده لغو شد' : 'سفارش ثبت شد') + ' · ' +
        statuses[result.order.status] + ' · #' + result.commandSeq : errors[result.code] || 'درخواست رد شد');
      sessionStorage.removeItem(this.storageKey);
      this.pending.set(null);
      if (response.ok && !command.cancel) this.quantity = null;
      await this.refresh();
    } catch {
      this.failed.set(true);
      this.message.set('رسید دریافت نشد. همان درخواست را دوباره بفرستید.');
    } finally { this.busy.set(false); }
  }
}
bootstrapApplication(Dashboard).catch(console.error);
