"use client"

import { useState } from "react"
import { useSearchParams } from "next/navigation"
import { Button } from "@/components/ui/button"
import { billing, count, date, month } from "@/lib/billing"
import styles from "../azure/Costs.module.css"

const usagePath = billing + "/azure-costs/uploads"
export type UsageFile = {
  id: string; month: string; billed: boolean; dataThrough: string; active: boolean; fileName: string
  uploadedAt: string; uploadedBy: string | null; rowCount: number; unmatchedCustomers: number
}

export function BillingTabs({ usage = false }: { usage?: boolean }) {
  const id = useSearchParams().get("customerId")
  const base = id ? `?customerId=${encodeURIComponent(id)}&` : "?"
  return <nav className="autopilot-workspace-tabs link-tabs" aria-label="Billing">
    <a href={base + "tab=estimates"} aria-current={usage ? undefined : "page"}>Estimates</a>
    <a href={base + "tab=usage"} aria-current={usage ? "page" : undefined}>Azure usage</a>
  </nav>
}

export default function AzureUsage({ initial, preview }: { initial: UsageFile[] | null; preview?: boolean }) {
  const [files, setFiles] = useState(initial)
  const [busy, setBusy] = useState(false)
  const [message, setMessage] = useState("")
  const [error, setError] = useState("")
  async function change(action: "upload" | "activate" | "delete", item?: UsageFile, file?: File) {
    if (busy || !files) return
    const previous = files.find(f => f.month === item?.month && !f.active)
    if (action === "delete" && !window.confirm(`Delete ${item?.fileName} for ${month(item!.month)}? ` +
      (item?.active ? previous ? `${previous.fileName} will become active again.` : "This removes the month from Azure costs." : "This cannot be undone."))) return
    setBusy(true)
    setMessage("")
    setError("")
    try {
      if (preview) {
        if (!item) return setMessage("Demo only. No file was uploaded.")
        const activate = action === "activate" ? item : item.active ? previous : null
        setFiles(files.filter(f => action !== "delete" || f.id !== item.id)
          .map(f => f.month === activate?.month ? { ...f, active: f.id === activate.id } : f))
      } else {
        const path = item ? "/" + item.id + (action === "activate" ? "/activate" : "") : ""
        const response = await fetch(usagePath + path, { method: action === "delete" ? "DELETE" : "POST", body: file,
          headers: file ? { "X-File-Name": encodeURIComponent(file.name) } : {} })
        if (!response.ok) {
          const body = await response.json()
          setError(body.message || "Could not change Azure usage. Reload the page and try again.")
          return
        }
        const updated = await fetch(usagePath, { cache: "no-store" })
        if (!updated.ok) throw new Error()
        setFiles(await updated.json())
      }
      setMessage(action === "upload" ? "Azure usage uploaded." : action === "activate" ? "Previous upload activated." : "Upload deleted.")
    } catch {
      setError("Could not confirm the change. Reload Azure usage before trying again.")
    } finally { setBusy(false) }
  }
  return <section className={`portal-page-stack ${styles.page}`}>
    <h1 className="page-heading">Billing</h1>
    <BillingTabs usage />
    <div><h2>Upload Azure usage</h2>
      <p>Download one month of daily rated usage from Partner Center billing. A valid file replaces that month immediately. Only the previous version is kept.</p>
    </div>
    {!files ? <p role="alert">Usage files are unavailable. Reload the page to try again.</p> : <>
      <form className={`${styles.row} ${styles.upload}`} onSubmit={event => {
        event.preventDefault()
        const input = event.currentTarget.elements.namedItem("usage") as HTMLInputElement
        if (input.files?.[0]) void change("upload", undefined, input.files[0])
      }}>
        <label>CSV or ZIP · up to 96 MB<input type="file" name="usage" accept=".csv,.zip" required disabled={busy} /></label>
        <Button type="submit" disabled={busy}>Upload usage</Button>
      </form>
      {busy && <p role="status">Updating Azure usage...</p>}
      {message && <p className="notice-banner notice-banner-success" role="status">{message}</p>}
      {error && <p className="notice-banner notice-banner-error" role="alert">{error}</p>}
      {!files.length ? <div className="empty-panel">No usage files yet. Upload a monthly export to show Azure costs.</div> :
        <div className="table-wrap autopilot-table-wrap"><table className={`ui-table ${styles.history}`} aria-label="Azure usage files">
          <thead><tr><th>Month</th><th>File</th><th>Uploaded by</th><th>Import</th><th>State</th><th>Actions</th></tr></thead>
          <tbody>{files.map(f => <tr key={f.id}>
            <td>{month(f.month)}<small>{f.billed ? "Billed" : "Open"}</small></td>
            <td>{f.fileName}<small>Data through {date(f.dataThrough)}</small></td>
            <td>{f.uploadedBy || "Former user"}<small>{date(f.uploadedAt, true)}</small></td>
            <td>{count(f.rowCount)} lines<small>{count(f.unmatchedCustomers)} unknown customers</small></td>
            <td>{f.active ? "Active" : "Previous"}</td>
            <td><div className={styles.actions}>
              {!f.active && <Button variant="outline" size="sm" disabled={busy} onClick={() => void change("activate", f)}>Activate previous</Button>}
              <Button variant="ghost" size="sm" aria-label={`Delete ${f.fileName}`} disabled={busy} onClick={() => void change("delete", f)}>Delete</Button>
            </div></td>
          </tr>)}</tbody>
        </table></div>}
    </>}
  </section>
}
