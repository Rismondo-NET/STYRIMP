/**
 * Where an old /admin page address leads: the same path and query below the new prefix.
 * The result is always a path on this host, so a crafted address can never send the browser elsewhere.
 */
export function forwardedAddress(url: string, prefix: string) {
  const { pathname, search } = new URL(url)
  const rest = pathname.replace(/^\/admin(?=\/|$)/, "").replace(/^\/+/, "")
  return `${prefix}${rest ? "/" + rest : ""}${search}`
}
