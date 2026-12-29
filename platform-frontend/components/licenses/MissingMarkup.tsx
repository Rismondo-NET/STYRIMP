/** Tells partner staff why the shop shows no prices, and where to change it. */
export function MissingMarkup({ href }: { href?: string }) {
  return <p className="notice-banner notice-banner-info" role="status">
    No markup is set for this customer, so licenses show “Price on request”. {href
      ? <a className="summary-link" href={href}>Set markup</a> : "Ask a partner administrator to set one under Billing."}
  </p>
}
