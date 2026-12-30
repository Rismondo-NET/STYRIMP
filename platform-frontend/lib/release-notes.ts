import { createElement as element, type ReactNode } from "react"

// Leave unfamiliar Markdown as text. Never interpret HTML or create resource elements.
const unsafe = /[\p{Cc}\p{Cf}\p{Default_Ignorable_Code_Point}\u2028\u2029]/u

function destination(label: string, address: string) {
  if (!/^https:\/\/[^/]/i.test(address) || /[\s\\]/.test(address) || unsafe.test(address)
    || !/[^\s\p{M}\u2800]/u.test(label)) return
  try {
    const url = new URL(address)
    if (url.username || url.password) return
    // A label that looks like a destination must literally name this host or URL.
    const normalized = label.normalize("NFKC").replace(/\u3002/g, ".")
    if (/[./:@]/.test(normalized) && ![url.host, url.href, url.href.replace(/\/$/, "")].includes(label)) return
    return url
  } catch { return }
}

// Each link scan stops at the next bracket. Each code span consumes its closing
// tick. Emphasis markers are paired within a bounded stack, never by rescanning.
function inline(line: string) {
  line = line.replace(/\t/g, " ")
  const links = !unsafe.test(line)
  const text = line.replace(/[\p{Cc}\p{Cf}\p{Default_Ignorable_Code_Point}\u2028\u2029]/gu, "�")
  const nodes: ReactNode[] = []
  const open: { marker: string; index: number }[] = []
  const tokens = /!?\[|\x60|\*+|_+/g
  let start = 0
  for (let match; (match = tokens.exec(text)); ) {
    const [marker] = match
    const key = match.index
    if (key > start) nodes.push(text.slice(start, key))
    start = tokens.lastIndex
    if (marker === "\x60") {
      const end = text.indexOf(marker, start)
      if (end >= 0) {
        nodes.push(element("code", { key }, text.slice(start, end)))
        start = tokens.lastIndex = end + 1
        continue
      }
    } else if (marker.endsWith("[")) {
      const link = /([^\[\]]+)\]\(([^\s()<>\[\]]+)\)/y
      link.lastIndex = start
      const found = link.exec(text)
      if (found) {
        const [, label, address] = found
        const url = links && destination(label, address)
        if (marker === "![") nodes.push(label)
        else if (url) nodes.push(element("a", { key, href: url.href, target: "_blank", rel: "noopener noreferrer" },
          [url.host, url.href, url.href.replace(/\/$/, "")].includes(label)
            ? element("bdi", { dir: "ltr" }, label)
            : [label, " (", element("bdi", { key: "host", dir: "ltr" }, url.host), ")"]))
        else nodes.push(text.slice(key, link.lastIndex))
        start = tokens.lastIndex = link.lastIndex
        continue
      }
    } else if (marker.length <= 2) {
      const previous = text[key - 1] || " ", next = text[start] || " "
      const last = open.at(-1)
      if (last?.marker === marker && /\S/.test(previous) && (marker[0] !== "_" || !/\w/.test(next))) {
        open.pop()
        const children = nodes.splice(last.index)
        nodes.push(element(marker.length === 2 ? "strong" : "em", { key }, children.slice(1)))
        continue
      }
      if (/\S/.test(next) && (marker[0] !== "_" || !/\w/.test(previous)) && open.length < 8)
        open.push({ marker, index: nodes.length })
    }
    nodes.push(marker)
  }
  nodes.push(text.slice(start))
  return nodes
}

export function releaseNotes(source: string) {
  const lines = source.replace(/\r\n?/g, "\n").split("\n")
  const blocks: ReactNode[] = []
  let first = 0, level = 2
  let list: { tag: string; key: number; start?: number; items: ReactNode[] } | undefined
  function finishList() {
    if (list) blocks.push(element(list.tag, { key: list.key, start: list.start }, list.items))
    list = undefined
  }
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i]
    const rule = /^\s*([*_-])(?:\s*\1){2,}\s*$/.test(line)
    const item = rule ? null : /^\s*(?:[-+*]|(\d{1,3})[.)])\s+(.*)$/.exec(line)
    if (item) {
      const tag = item[1] ? "ol" : "ul"
      if (list?.tag !== tag) {
        finishList()
        list = { tag, key: i, start: item[1] ? Number(item[1]) : undefined, items: [] }
      }
      list.items.push(element("li", { key: i }, inline(item[2])))
      continue
    }
    finishList()
    if (!line.trim()) continue
    if (rule) {
      blocks.push(element("hr", { key: i }))
      continue
    }
    const fence = /^ {0,3}(\x60{3,}|~{3,})/.exec(line)
    const heading = /^ {0,3}(#{1,6})\s+(\S.*)$/.exec(line)
    if (fence) {
      const key = i
      const code: string[] = []
      while (++i < lines.length && lines[i].trim() !== fence[1])
        code.push(lines[i].replace(/(?!\t)[\p{Cc}\p{Cf}\p{Default_Ignorable_Code_Point}]/gu, "�"))
      blocks.push(element("pre", { key }, element("code", null, code.join("\n"))))
    } else if (heading) {
      first ||= heading[1].length
      level = Math.min(6, level + 1, Math.max(3, 3 + heading[1].length - first))
      blocks.push(element("h" + level, { key: i }, inline(heading[2])))
    } else blocks.push(element("p", { key: i }, inline(line)))
  }
  finishList()
  return blocks
}
