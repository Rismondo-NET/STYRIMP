"use client"

import { useRouter } from "next/navigation"
import { useEffect, useRef, useState } from "react"
import { Button } from "@/components/ui/button"
import { backupOnce, previewBackupRequest, type BackupReport } from "@/lib/backup-now"
import styles from "./FinishSetup.module.css"

/** One explicit backup with the settings that exist. It never changes the schedule and is never started by itself. */
export default function BackupNow({ primary = false, preview = false, request = fetch }: { primary?: boolean; preview?: boolean; request?: typeof fetch }) {
  const router = useRouter()
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState<BackupReport | null>(null)
  const stop = useRef<AbortController | null>(null)
  useEffect(() => () => stop.current?.abort(), [])

  async function run() {
    const control = new AbortController()
    stop.current = control
    setBusy(true)
    const verified = await backupOnce(preview ? previewBackupRequest() : request, control.signal, setMessage, preview ? { poll: 300 } : undefined)
    if (control.signal.aborted) return
    setBusy(false)
    // The page reads the host again, so the step closes only on what the host lists.
    if (verified && !preview) router.refresh()
  }

  return <>
    <Button type="button" variant={primary ? "default" : "outline"} disabled={busy} onClick={() => void run()}>{busy ? "Backing up..." : "Back up now"}</Button>
    {message && <span className={styles.result} role={message.tone}>{message.text}</span>}
  </>
}
