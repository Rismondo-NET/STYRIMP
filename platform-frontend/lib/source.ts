// Operators of a fork set this before building the web image. See docs/INSTALL.md.
export const sourceRepository = ""
const upstream = "https://github.com/Rismondo-NET/STYRIMP"

// A build without a release tag names its exact public commit instead.
export function sourceLink(version: string, repository = sourceRepository, revision = process.env.STYRIMP_REVISION) {
  let base = upstream
  if (/^https:\/\/[^/]/i.test(repository) && !/[\s\\?#@]/.test(repository)) {
    const url = URL.parse(repository)
    if (url && url.pathname !== "/") base = url.href.replace(/\/+$/, "")
  }
  return `${base}/tree/${/^[0-9a-f]{40}$/.test(revision ?? "") ? revision : `v${encodeURIComponent(version)}`}`
}
