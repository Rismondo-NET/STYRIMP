import { COLUMNS, escapeCell, MODE_FIELDS, SINGLE_DEVICE_CSV_HEADER, type SingleDeviceForm, type SingleDeviceIdentityMode } from "./single-device.ts"

export type Mode = SingleDeviceIdentityMode
export type Row = SingleDeviceForm & {
  groupTag: string
  mode: Mode
  id: string
  edited: boolean
  refusal?: string
  cleared?: boolean
}
const columns = [...COLUMNS, "groupTag"] as const
export type Field = typeof columns[number]
export const labels = {
  serialNumber: "Serial number", manufacturer: "Manufacturer", model: "Model",
  hardwareHash: "Hardware hash", windowsProductId: "Windows product ID", groupTag: "Group tag",
}
export const maxRows = 5000
export const maxBytes = 10 * 1024 * 1024
const header = SINGLE_DEVICE_CSV_HEADER + ",Group Tag"
const limit = "Use up to 5,000 rows. No rows changed."

let nextId = 0
export function blank(mode: Mode, reuse?: Row): Row {
  return {
    id: String(++nextId), mode, edited: false, serialNumber: "", windowsProductId: "", hardwareHash: "", groupTag: "",
    manufacturer: mode === "serial" && reuse ? reuse.manufacturer : "",
    model: mode === "serial" && reuse ? reuse.model : "",
  }
}

// A replacement hash or product ID must not inherit another device's identifiers.
export function editRow(row: Row, values: Partial<Record<Field, string>>): Row {
  const primary = row.mode === "serial" ? "serialNumber" : row.mode
  const next = { ...row, edited: true, refusal: undefined }
  if (values[primary] !== undefined && values[primary] !== row[primary]) {
    for (const key of COLUMNS) {
      if (!MODE_FIELDS[row.mode].includes(key) && row[key] && values[key] === undefined) {
        next[key] = ""
        next.cleared = true
      }
    }
  }
  return { ...next, ...values }
}

export function fields(row: Row): Field[] {
  const primary: Field[] = [...MODE_FIELDS[row.mode]]
  return [...primary, ...columns.filter(key => row[key] && !primary.includes(key))]
}

function identity(row: Row) {
  if (row.hardwareHash.trim()) return "hash:" + row.hardwareHash.trim()
  if (row.windowsProductId.trim()) return "product:" + row.windowsProductId.trim().toUpperCase()
  if (row.serialNumber.trim() && row.manufacturer.trim() && row.model.trim())
    return "tuple:" + [row.serialNumber.trim(), row.manufacturer, row.model].join("\u001f")
  return ""
}

// An empty row, an automatic group selection or typing and erasing a value loses nothing.
export function hasDeviceDetails(rows: Row[], name: string) {
  return Boolean(name.trim()) || rows.some(row => row.edited && columns.some(field => row[field].trim()))
}

export function validate(rows: Row[]) {
  const keys = rows.map(identity)
  const counts = new Map<string, number>()
  for (const key of keys) counts.set(key, (counts.get(key) ?? 0) + 1)
  return rows.map((row, i) => {
    if (!row.edited) return null
    const missing = MODE_FIELDS[row.mode].find(field => !row[field].trim())
    const field = keys[i].startsWith("hash:") ? "hardwareHash" : keys[i].startsWith("product:") ? "windowsProductId" : "serialNumber"
    if (!keys[i] && missing) return { field: missing, message: labels[missing] + " missing" }
    if (counts.get(keys[i])! > 1) return { field, message: "Duplicate" }
    return { field, message: row.refusal ?? "" }
  })
}

export function registrationCsv(rows: Row[]) {
  return [header, ...rows.filter(row => row.edited).map(row => columns.map(key => escapeCell(row[key])).join(","))].join("\r\n")
}

// CsvHelper counts logical records, including the header. Empty editor slots never reach the parser.
export function refusals(rows: Row[], details: unknown, message: string) {
  const sent = rows.filter(row => row.edited)
  const errors = new Map<string, string>()
  if (Array.isArray(details)) for (const detail of details) {
    const row = sent[detail?.rowNumber - 2]
    if (row && Number.isInteger(detail.rowNumber) && typeof detail.message === "string")
      errors.set(row.id, detail.message)
  }
  if (!errors.size && sent.length === 1 && message.includes("could not find this device")) errors.set(sent[0].id, message)
  return rows.map(row => ({ ...row, refusal: errors.get(row.id) }))
}

export function decodeCsv(bytes: ArrayBuffer) {
  try {
    return new TextDecoder("utf-8", { fatal: true }).decode(bytes)
  } catch {
    const data = new Uint8Array(bytes)
    if (data.some(byte => [0x81, 0x8d, 0x8f, 0x90, 0x9d].includes(byte)) || (data[0] === 0xef && data[1] === 0xbb && data[2] === 0xbf))
      throw new Error("Save the file as UTF-8 CSV and import it again.")
    return new TextDecoder("windows-1252").decode(bytes)
  }
}

function records(text: string, separator: string) {
  const result: string[][] = []
  let record: string[] = []
  let value = "", quoted = false, closed = false
  const quotes = "Check the quotation marks. No rows changed."
  for (let i = 0; i <= text.length; i++) {
    const c = text[i]
    if (quoted) {
      if (c === undefined) throw new Error(quotes)
      if (c !== '"') value += c
      else if (text[i + 1] === '"') { value += '"'; i++ }
      else { quoted = false; closed = true }
    } else if (c === separator || c === "\n" || c === "\r" || c === undefined) {
      record.push(value)
      value = ""
      closed = false
      if (c === separator) continue
      if (record.length > 1 || record[0]) result.push(record)
      if (result.length > maxRows + 1) throw new Error(limit)
      record = []
      if (c === "\r" && text[i + 1] === "\n") i++
    } else if (closed) throw new Error(quotes)
    else if (!value && c === '"') quoted = true
    else value += c
  }
  return result
}

const aliases = new Map(columns.flatMap((key, index) => [labels[key], header.split(",")[index]].map(label => [label.toLowerCase(), key] as const)))

export function insertRows(rows: Row[], source: string, mode: Mode, at?: { index: number; column: number }, reuse = true) {
  const text = source.replace(/^\uFEFF/, "")
  if (text.includes("\0")) throw new Error("Save the file as UTF-8 CSV and import it again.")
  const first = text.split(/[\r\n]/, 1)[0]
  const separator = at || first.includes("\t") ? "\t" : first.includes(";") ? ";" : ","
  const data = records(text, separator)
  const titles = data[0]?.map(value => value.trim()) ?? []
  const headings = titles.map(value => value.toLowerCase())
  const keys = headings.map(value => aliases.get(value))
  const assignedUser = headings.includes("assigned user")
  const named = !at || keys.some(Boolean) || assignedUser
  if (named) {
    data.shift()
    const known = keys.filter((key): key is Field => Boolean(key))
    const quote = (value: string) => `"${value.replace(/[\u0000-\u001f]/g, " ").slice(0, 40)}"`
    const unsupported = titles.filter((title, i) => !keys[i] && headings[i] !== "assigned user" && (title || data.some(record => record[i])))
    // Say which column is the problem, so the file can be fixed without guessing.
    if (unsupported.length)
      throw new Error(`${unsupported.length === 1 ? "Column" : "Columns"} ${unsupported.map(title => title ? quote(title) : "without a heading").join(", ")} ${unsupported.length === 1 ? "is" : "are"} not supported. Use the template. No rows changed.`)
    const repeated = known.filter((key, i) => known.indexOf(key) !== i)
    if (repeated.length) throw new Error(`Column ${quote(labels[repeated[0]])} appears more than once. Keep one. No rows changed.`)
    if (!known.length) throw new Error("No column heading matches the template. Use the template. No rows changed.")
  }
  if (!data.length) throw new Error("Include at least one device row.")
  // Headed data describes new devices. Never combine it with an existing identity.
  const list = named ? rows.filter(row => row.edited) : rows.slice()
  const start = named ? list.length : at!.index
  if (start + data.length > maxRows) throw new Error(limit)
  const target = named ? keys : fields(rows[start]).slice(at!.column)
  const startMode = named ? mode : rows[start].mode
  for (const [offset, cells] of data.entries()) {
    const index = start + offset
    if (!named && list[index] && list[index].mode !== startMode)
      throw new Error("The paste crosses different identification methods. Paste into one method at a time. No rows changed.")
    if (cells.length > target.length) throw new Error("Columns do not fit. Paste from the first cell or use the template. No rows changed.")
    const values: Partial<Record<Field, string>> = {}
    cells.forEach((value, i) => {
      const field = target[i]
      if (field) values[field] = value
    })
    const row = editRow(list[index] ?? blank(startMode, !named && reuse ? list[index - 1] : undefined), values)
    if (named) row.mode = row.hardwareHash.trim() ? "hardwareHash" : row.windowsProductId.trim() ? "windowsProductId"
      : row.serialNumber || row.manufacturer || row.model || keys.includes("serialNumber") ? "serial" : keys.includes("hardwareHash") ? "hardwareHash" : "windowsProductId"
    list[index] = row
  }
  return { rows: list, start, count: data.length, assignedUser }
}
