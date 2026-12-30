/** Tells partner staff why the shop shows no prices, and where to change it. */
export function MissingMarkup({ href, customerHref }: { href?: string; customerHref?: string }) {
  return <p className="notice-banner notice-banner-info" role="status">
    No markup is set for this customer, so licenses show “Price on request”. {href
      ? <><a className="summary-link" href={href}>Set default markup</a>{customerHref && <> for all customers, or <a className="summary-link" href={customerHref}>set one for this customer</a></>}.</>
      : "Ask a partner administrator to set one under Settings > Markup and customers."}
  </p>
}
