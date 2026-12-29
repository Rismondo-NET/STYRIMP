/** Keeps a tab or filter in the address, so it survives a reload and a change of customer. Empty values leave it. */
export function keepInAddress(values: Record<string, string>) {
  const url = new URL(location.href)
  for (const [key, value] of Object.entries(values)) {
    if (value) url.searchParams.set(key, value)
    else url.searchParams.delete(key)
  }
  window.history.replaceState(null, "", url)
}
