/** Labels that partner staff put on customers. The rules are the same as in the API, which has the last word. */
export const maxTags = 10
export const maxTagLength = 32
/** Tags in one filter. The API refuses more. */
export const maxFilterTags = 5

export type TagUse = { name: string; customers: number }

// Control, format, separator, private-use, unassigned and lone surrogate characters. Tabs and line breaks are control characters.
const hidden = /[\p{Cc}\p{Cf}\p{Zl}\p{Zp}\p{Co}\p{Cn}\p{Cs}]/u
// Compares like the API: one character at a time, so ß stays ß and both forms of the Greek sigma match.
// A letter outside ASCII never equals an ASCII letter, for example the dotless ı and I.
const fold = (text: string) => [...text].map(char => {
  let other = char.toUpperCase()
  // Some letters become two in upper case, for example ᾀ and ᾈ. Those pairs share a lower case letter.
  if ([...other].length > 1) other = char.toLowerCase()
  return [...other].length === 1 && (other > "\x7f" || char <= "\x7f") ? other : char
}).join("")
const same = (a: string, b: string) => fold(a) === fold(b)

/** One tag as it is stored. The error is plain language. */
export function normalizeTag(input: string): { tag: string; error: null } | { tag: null; error: string } {
  if (hidden.test(input)) return { tag: null, error: "Tags cannot contain control or hidden characters." }
  const tag = input.replace(/\s+/gu, " ").trim().normalize("NFC")
  const length = [...tag].length
  return length < 1 || length > maxTagLength ? { tag: null, error: `Enter a tag of 1 to ${maxTagLength} characters.` } : { tag, error: null }
}

/** Adds typed text to a list. A tag in use in another spelling keeps that spelling. */
export function addTag(tags: string[], input: string, inUse: string[]): { tags: string[]; error: null } | { tags: null; error: string } {
  const result = normalizeTag(input)
  if (result.error !== null) return { tags: null, error: result.error }
  const tag = result.tag
  const existing = tags.find(entry => same(entry, tag))
  if (existing !== undefined) return { tags: null, error: `"${existing}" is already on this customer.` }
  if (tags.length >= maxTags) return { tags: null, error: `A customer can have up to ${maxTags} tags.` }
  return { tags: sortTags([...tags, inUse.find(entry => same(entry, tag)) ?? tag]), error: null }
}

export const removeTag = (tags: string[], tag: string) => tags.filter(entry => entry !== tag)
export const sortTags = (tags: string[]) => [...tags].sort((a, b) => a.localeCompare(b, "en", { sensitivity: "base" }) || (a < b ? -1 : a > b ? 1 : 0))
export const sameTags = (a: readonly string[], b: readonly string[]) => a.length === b.length && a.every(tag => b.some(entry => same(entry, tag)))

/** Tags that other customers have and this list does not, those that contain the typed text first. */
export function suggestTags(all: readonly TagUse[], chosen: readonly string[], typed: string, limit = 8) {
  const needle = fold(typed.trim())
  return all.filter(({ name }) => !chosen.some(entry => same(entry, name)) && fold(name).includes(needle))
    .sort((a, b) => Number(fold(b.name).startsWith(needle)) - Number(fold(a.name).startsWith(needle)) || b.customers - a.customers
      || a.name.localeCompare(b.name)).slice(0, limit)
}

/** The query values for a list or an export: a JSON list of tags and, with "No tags", the flag. */
export function tagQuery(tags: readonly string[], untagged: boolean) {
  const query: Record<string, string> = {}
  if (tags.length) query.tags = JSON.stringify(tags)
  if (untagged) query.untagged = "true"
  return query
}
