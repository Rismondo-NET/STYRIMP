export type BackupValues = { enabled: boolean; time: string; keep: number }
export type BackupEntry = { at: string; sizeBytes: number; verified: boolean }
export type BackupResult = { at: string; requestId: string; state: keyof typeof backupMessages }
export type BackupStatus = {
  revision: string
  values: BackupValues
  pending: boolean
  freeBytes: number
  lowSpace: boolean
  lastRun: BackupResult | null
  lastResult: BackupResult | null
  backups: BackupEntry[]
  total: number
}

export const backupMessages = {
  verified: "Backup verified.",
  saved: "Backup settings saved.",
  busy: "The host is busy. Wait for maintenance to finish and try again.",
  space: "There is too little disk space. Free some space and try again.",
  interrupted: "The backup was interrupted. Check the list before trying again.",
  failed: "The backup failed. Check disk space and database access, then try again.",
}

// Inventory timestamps come from the UTC stamp in the dump name.
export function backupStamp(at: string) {
  const date = new Date(at)
  return Number.isNaN(date.getTime()) ? "—" : date.toISOString().slice(0, 19).replace(/[-:]/g, "").replace("T", "-")
}

export function backupSize(bytes: number) {
  const scale = bytes < 1024 ? 0 : Math.min(Math.floor(Math.log2(bytes) / 10), 4)
  return `${Number((bytes / 1024 ** scale).toFixed(1))} ${["B", "KiB", "MiB", "GiB", "TiB"][scale]}`
}

export function validSchedule({ time, keep }: BackupValues) {
  return /^(?:[01]\d|2[0-3]):[0-5]\d$/.test(time) && Number.isInteger(keep) && keep >= 1 && keep <= 90
}
