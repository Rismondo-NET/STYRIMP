export type SingleDeviceIdentityMode = "hardwareHash" | "windowsProductId" | "serial"

export type SingleDeviceForm = {
  serialNumber: string
  windowsProductId: string
  hardwareHash: string
  manufacturer: string
  model: string
}

export const SINGLE_DEVICE_CSV_HEADER = "Device Serial Number,Windows Product ID,Hardware Hash,Manufacturer name,Device model"

export const COLUMNS = ["serialNumber", "windowsProductId", "hardwareHash", "manufacturer", "model"] as const

export const MODE_FIELDS: Record<SingleDeviceIdentityMode, readonly (keyof SingleDeviceForm)[]> = {
  hardwareHash: ["hardwareHash"],
  windowsProductId: ["windowsProductId"],
  serial: ["serialNumber", "manufacturer", "model"],
}

export function escapeCell(value: string) {
  return /[",\r\n]/.test(value) ? `"${value.replaceAll('"', '""')}"` : value
}

/**
 * Only the fields of the chosen identity are sent. The form keeps what was typed for another identity,
 * and the server would otherwise register the device by that hidden value.
 */
export function buildSingleDeviceCsv(form: SingleDeviceForm, mode: SingleDeviceIdentityMode) {
  const fields = MODE_FIELDS[mode]
  const row = COLUMNS.map((column) => fields.includes(column) ? escapeCell(form[column].trim()) : "")
  return `${SINGLE_DEVICE_CSV_HEADER}\n${row.join(",")}`
}
