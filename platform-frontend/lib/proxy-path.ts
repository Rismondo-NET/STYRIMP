const isSegment = (value: string) => value !== "" && value !== "." && value !== ".." && !/[/\\]/.test(value)

// Next has decoded each segment. Keep data separate from URL syntax and leave
// routes with their own limits and authorisation to their dedicated handlers.
// ASP.NET matches those paths case-insensitively, even when Next did not.
export function platformPath(segments: string[]) {
  if (!segments.every(isSegment)) return null
  const path = segments.map(encodeURIComponent).join("/")
  if (/^admin\/(?:billing|updates|certificate\/credentials)(?:\/|$)/i.test(path) ||
      /^admin\/(?:client-secrets(?:\/[^/]+)?|customers\/(?:verify|[^/]+\/reactivate))$/i.test(path)) return null
  return `/api/v1/${path}`
}

/** Builds an API path from literal text and encoded values. A value that is not one plain segment gives a path the proxy refuses. */
export function apiPath(text: TemplateStringsArray, ...values: string[]) {
  if (values.some(value => !isSegment(value))) return ""
  return text.reduce((path, part, index) => path + encodeURIComponent(values[index - 1]) + part)
}

/** The path that leaves this server has to be the path that was checked. */
export function isApiPath(path: string) {
  const pathname = path.split("?", 1)[0]
  return pathname.startsWith("/api/") && !/%(?:2f|5c)/i.test(pathname) && new URL(pathname, "http://api").pathname === pathname
}

export function isCustomerModulesPath(path: string) {
  return /^\/api\/v1\/customers\/[^/]+\/modules\/?$/i.test(path.split("?", 1)[0])
}

export function isAccountingSettingsPath(path: string) {
  return /^\/api\/v1\/admin\/accounting(?:\/customers\/[^/]+)?\/?$/i.test(path.split("?", 1)[0])
}

export function isFlytimpPath(path: string) {
  return /^\/api\/v1\/admin\/customers\/[^/]+\/flytimp(?:\/visibility)?\/?$/i.test(path.split("?", 1)[0])
}

/** A person's own favourite licenses for one customer, in the partner console or the customer portal. */
export function isFavouritesPath(path: string) {
  return /^\/api\/v1\/(?:admin\/)?customers\/[^/]+\/licenses\/favourites\/?$/i.test(path.split("?", 1)[0])
}

/** The tags that partner administrators put on one customer. */
export function isCustomerTagsPath(path: string) {
  return /^\/api\/v1\/admin\/customers\/[^/]+\/tags\/?$/i.test(path.split("?", 1)[0])
}
