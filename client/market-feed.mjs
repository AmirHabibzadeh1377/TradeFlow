// Supply an unstarted SignalR HubConnection with automatic reconnect enabled.
export function marketFeed(connection, symbol, snapshot, render, stale) {
  let state, syncing = true, generation = 0, pending = [], retry, closed = false;

  function apply(frame) {
    if (frame.seq <= state.seq) return;
    if (frame.seq !== state.seq + 1) {
      pending.push(frame);
      stale(Error("Market sequence gap"));
      void sync(false);
      return;
    }
    const trades = [...frame.trades].reverse().concat(state.trades).slice(0, 100);
    state = { ...frame, trades };
    render(state);
  }

  async function sync(join) {
    const id = ++generation;
    syncing = true;
    clearTimeout(retry);
    try {
      if (join) await connection.invoke("Join", symbol);
      if (id !== generation) return;
      const fresh = await snapshot(symbol);
      if (id !== generation) return;
      if (fresh.symbol !== symbol || (state && fresh.seq < state.seq))
        throw Error("Stale snapshot");
      pending.sort((a, b) => a.seq - b.seq);
      const next = pending.find(frame => frame.seq > fresh.seq);
      if (next && next.seq > fresh.seq + 1) throw Error("Snapshot behind market");
      state = fresh;
      render(state);
      syncing = false;
      const buffered = pending;
      pending = [];
      for (const frame of buffered) {
        if (syncing) pending.push(frame);
        else apply(frame);
      }
    } catch (error) {
      if (id !== generation) return;
      stale(error);
      retry = setTimeout(() => sync(join), 1000);
    }
  }

  function receive(frame) {
    if (closed || frame.symbol !== symbol) return;
    if (!syncing) apply(frame);
    else {
      pending.push(frame);
      if (pending.length > 1024) pending = pending.slice(-1024);
    }
  }

  connection.on("MarketFrame", receive);
  connection.onreconnecting(error => {
    generation++;
    clearTimeout(retry);
    syncing = true;
    stale(error);
  });
  connection.onreconnected(() => { if (!closed) return sync(true); });
  connection.onclose(error => {
    generation++;
    clearTimeout(retry);
    if (!closed) stale(error);
  });
  return {
    async start() { await connection.start(); if (!closed) await sync(true); },
    async stop() {
      closed = true;
      generation++;
      clearTimeout(retry);
      connection.off("MarketFrame", receive);
      await connection.stop();
    }
  };
}
