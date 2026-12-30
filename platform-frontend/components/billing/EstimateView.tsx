import InventoryUpdate from "@/components/InventoryUpdate"
import { formatDate, formatDateTime } from "@/lib/datetime"
import { count, cycle, estimateStatus, money, month, percent, type AdminLine, type Estimate, type Line } from "@/lib/billing"
import { Table, TableWrap } from "@/components/ui/table"

export default function EstimateView({ estimate, customerId, admin = false }: { customerId?: string; estimate: Estimate<Line | AdminLine>; admin?: boolean }) {
  const rows = estimate.subscriptions.map((item) => "subscription" in item
    ? item : { subscription: item, pricing: null, daysToRenewal: null })
  const failed = estimate.lastSyncStatus === "failed" || estimate.lastSyncStatus === "error"
  const stale = estimate.subscriptionsReadAt && Date.parse(estimate.asOf) - Date.parse(estimate.subscriptionsReadAt) > 48 * 60 * 60 * 1000
  const heading = <div className="billing-heading">
    <h2>Recurring estimate · excl. VAT</h2>
    <p>Calculated {formatDateTime(estimate.asOf)} Vienna time{estimate.listMonth ? ` · Price list ${month(estimate.listMonth)} (UTC)` : ""}</p>
    <p className={failed || stale ? "notice-banner notice-banner-warning" : undefined}>{estimateStatus(estimate)}{stale && !failed ? ". The estimate may be out of date." : null}<InventoryUpdate area="licenses" admin={admin} customerId={customerId} at={estimate.subscriptionsReadAt} /></p>
  </div>
  if (!rows.length) return <>{heading}<div className="empty-panel">
    <strong>{estimate.subscriptionsReadAt ? "No active license subscriptions in the last sync" : "No subscription estimate available"}</strong>
    <p>{admin ? "Sync this customer’s licenses to check for subscriptions." : "Ask your partner to check the license sync if you expect to see subscriptions here."}</p>
  </div></>
  const missing = rows.filter(x => x.subscription.total === null).length
  return <>
    {heading}
    <p>This estimate uses current list prices, excludes VAT and is not an invoice. List price changes apply at renewal.</p>
    <div className="billing-totals">
      {estimate.totals.map(t => <span key={t.currency + t.billingCycle}>{cycle(t.billingCycle)} <strong>{money(t.amount, t.currency)}</strong></span>)}
      {missing > 0 && <span>{count(missing)} {missing === 1 ? "subscription" : "subscriptions"} excluded · Price on request</span>}
    </div>
    {admin && <div className="billing-row" aria-label="Upcoming automatic renewals">
      <strong>Renewals within</strong>{[30, 60, 90].map(days => <span key={days}>{days} days · {count(rows.filter(row =>
        row.daysToRenewal !== null && row.daysToRenewal >= 0 && row.daysToRenewal <= days).length)}</span>)}
    </div>}
    <TableWrap><Table className={admin ? "billing-estimate" : undefined} aria-label="Subscription estimates excl. VAT">
      <thead><tr><th>Subscription</th><th className="billing-number">Quantity</th><th>Cycle</th>
        {admin && <><th className="billing-number">Unit cost</th><th className="billing-number">Markup</th><th className="billing-number">ERP</th></>}
        <th className="billing-number">Unit estimate</th><th className="billing-number">Total estimate</th><th>Current term</th>
      </tr></thead>
      <tbody>{rows.map(({ subscription: s, pricing: p }) => <tr key={s.id}>
        <td>{s.name}</td><td data-label="Quantity" className="billing-number">{s.quantity === null ? "—" : count(s.quantity)}</td><td data-label="Cycle">{cycle(s.billingCycle)}</td>
        {admin && <><td data-label="Unit cost" className="billing-number">{p ? money(p.cost, s.currency) : "—"}</td>
          <td data-label="Markup" className="billing-number">{p ? percent(p.markupPercent) : "—"}</td>
          <td data-label="ERP" className="billing-number">{p?.erpPrice == null ? "—" : money(p.erpPrice, s.currency)}</td></>}
        <td data-label="Unit estimate" className="billing-number">{s.unitPrice === null ? "Price on request" : money(s.unitPrice, s.currency)}
          {admin && p?.aboveErp && <small>Above ERP</small>}</td>
        <td data-label="Total estimate" className="billing-number">{s.total === null ? "—" : money(s.total, s.currency)}</td>
        <td data-label="Current term">{s.noEndDate ? "No end date" : <>{formatDate(s.termEnd, "Unknown")}<small>{s.autoRenew === true ? "Auto-renew on" : s.autoRenew === false ? "Auto-renew off. Check what happens at term end." : "Term end"}</small></>}</td>
      </tr>)}</tbody>
    </Table></TableWrap>
    {admin && <p className="billing-note">All amounts are per billing cycle, excl. VAT. Markup cannot be negative, so the selling price cannot fall below cost. ERP is the estimated retail price.</p>}
  </>
}
