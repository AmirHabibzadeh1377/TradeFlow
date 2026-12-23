import test from "node:test";
import assert from "node:assert/strict";
import { marketFeed } from "./market-feed.mjs";

test("join before snapshot, buffer, deduplicate, repair a gap and rejoin", async () => {
  const events = [], seen = [];
  const hub = {
    start() {}, stop() {}, off() {},
    on(_, cb) { this.send = cb; },
    invoke(method, symbol) { events.push([method, symbol]); },
    onreconnecting(cb) { this.down = cb; },
    onreconnected(cb) { this.up = cb; },
    onclose() {}
  };
  const frame = seq => ({symbol:"DEMO", seq, bids:[], asks:[], trades:[]});
  let seq = 2;
  const feed = marketFeed(hub, "DEMO", async symbol => {
    events.push(["snapshot", symbol]);
    hub.send(frame(seq));
    hub.send(frame(seq + 1));
    return frame(seq);
  }, view => seen.push(view.seq), () => {});
  await feed.start();
  hub.send(frame(3));
  hub.send({...frame(4), symbol:"ALT"});
  seq = 6;
  hub.send(frame(6));
  await new Promise(resolve => setImmediate(resolve));
  hub.down();
  seq = 9;
  await hub.up();
  assert.deepEqual(seen, [2,3,6,7,9,10]);
  assert.deepEqual(events.map(x => x[0]), ["Join","snapshot","snapshot","Join","snapshot"]);
  await feed.stop();
});

test("lagging snapshot backs off without rendering a gap", async () => {
  const hub = {
    start() {}, stop() {}, off() {}, invoke() {},
    on(_, cb) { this.send = cb; }, onreconnecting() {}, onreconnected() {}, onclose() {}
  };
  let reads = 0, stale = false;
  const seen = [];
  const feed = marketFeed(hub, "ALT", async symbol => {
    reads++;
    return {symbol, seq:reads > 2 ? 5 : 1, trades:[]};
  }, frame => seen.push(frame.seq), () => { stale = true; });
  try {
    await feed.start();
    hub.send({symbol:"ALT", seq:5, trades:[]});
    assert.ok(stale);
    await new Promise(resolve => setImmediate(resolve));
    assert.equal(reads, 2);
    assert.deepEqual(seen, [1]);
  } finally { await feed.stop(); }
});
