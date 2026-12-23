export interface Level { priceTicks: number; quantity: number }
export interface Fill extends Level { tradeId: string }
export interface Frame { symbol: string; seq: number; bids: Level[]; asks: Level[]; trades: Fill[] }
export type Side = 'Buy' | 'Sell';
export type Kind = 'Limit' | 'Market';
export interface Entry {
  acceptedSeq: number; side: Side; kind: Kind; tif: string; priceTicks: number | null;
  reason: string | null; executions: Fill[];
  order: { orderId: string; status: string; originalQty: number; filledQty: number;
    leavesQty: number; cancelledQty: number; expiredQty: number; averagePriceTicks: number | null };
}
export interface Submission { key: string; body?: string; cancel?: string }
export const statuses: Record<string,string> = {
  Open:'در صف', PartiallyFilled:'اجرای جزئی', Filled:'تکمیل شده', Cancelled:'لغو شده', Expired:'منقضی'
};
export const errors: Record<string,string> = {
  SessionLimit:'ظرفیت این نماد تکمیل شده است. نماد دیگری انتخاب کنید.',
  OrderNotFound:'سفارش پیدا نشد', OrderClosed:'سفارش قبلاً بسته شده است',
  DuplicateOrderId:'شناسهٔ سفارش تکراری است', IdempotencyConflict:'این کلید به درخواست دیگری تعلق دارد',
  InvalidQuantity:'تعداد نامعتبر است', InvalidPrice:'قیمت نامعتبر است', InvalidFormat:'اطلاعات سفارش را بررسی کنید',
  InvalidTimeInForce:'اعتبار سفارش نامعتبر است', Unauthorized:'کاربر آزمایشی را دوباره انتخاب کنید'
};
