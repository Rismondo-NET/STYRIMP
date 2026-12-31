// Imperative navigation must ask before router.push starts fetching the next page.
const eventName = "styrimp:leave"
type Action = () => void

export function requestLeave(proceed: Action) {
  if (window.dispatchEvent(new CustomEvent(eventName, { cancelable: true, detail: proceed }))) proceed()
}

export function linkDestination(event: MouseEvent, link: HTMLAnchorElement, current: Location) {
  if (event.defaultPrevented || event.button !== 0 || event.ctrlKey || event.metaKey || event.shiftKey || event.altKey ||
      link.hasAttribute("download") || (link.target && link.target.toLowerCase() !== "_self")) return
  const url = new URL(link.href)
  if (url.protocol !== "http:" && url.protocol !== "https:") return
  if (url.href.includes("#") && url.href.split("#")[0] === current.href.split("#")[0]) return
  return url.href
}

/** Installed only while the open form has something to lose. No synthetic history entries. */
export function watchLeave(ask: (proceed: Action) => void) {
  function leave(event: Event) {
    event.preventDefault()
    ask((event as CustomEvent<Action>).detail)
  }
  function follow(event: MouseEvent) {
    const link = event.target instanceof Element && event.target.closest<HTMLAnchorElement>("a[href]")
    if (!link) return
    const href = linkDestination(event, link, location)
    if (!href) return
    event.preventDefault()
    event.stopPropagation()
    ask(() => location.assign(href))
  }
  function traverse(event: NavigateEvent) {
    if (event.navigationType !== "traverse" || event.hashChange || !event.cancelable || event.defaultPrevented) return
    const key = event.destination.key
    if (!key) return
    event.preventDefault()
    ask(() => window.navigation.traverseTo(key))
  }
  function warn(event: BeforeUnloadEvent) {
    event.preventDefault()
    event.returnValue = true
  }
  window.addEventListener(eventName, leave)
  document.addEventListener("click", follow, true)
  window.navigation?.addEventListener("navigate", traverse)
  window.addEventListener("beforeunload", warn)
  return () => {
    window.removeEventListener(eventName, leave)
    document.removeEventListener("click", follow, true)
    window.navigation?.removeEventListener("navigate", traverse)
    window.removeEventListener("beforeunload", warn)
  }
}
