import type { Frame } from '../web/src/models';
export function marketFeed(connection: unknown, symbol: string,
  snapshot: (symbol: string) => Promise<Frame>, render: (frame: Frame) => void,
  stale: (error?: unknown) => void): {start(): Promise<void>; stop(): Promise<void>};
