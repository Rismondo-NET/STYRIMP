"use client"

import { useId } from "react"
import { readSeatFields, seatCountPatch, type SeatFields } from "@/lib/assigned-seats"
import styles from "./Requests.module.css"

type Props = { value: SeatFields; now: number; disabled?: boolean; label?: string; onChange: (patch: SeatFields) => void }

export default function AssignedSeatsFields({ value, now, disabled, label = "Assigned seats (optional)", onChange }: Props) {
  const hint = useId()
  const { error } = readSeatFields(value, now)
  return <fieldset className={styles.seats} aria-describedby={hint} disabled={disabled}>
    <legend className="sr-only">Assigned seats, entered by staff</legend>
    <label><span className="field-label">{label}</span>
      <input className="ui-input" inputMode="numeric" value={value.assignedSeats ?? ""}
        onChange={event => onChange(seatCountPatch(value, event.target.value, now))} /></label>
    <label><span className="field-label">Read on (DD.MM.YYYY)</span>
      <input className="ui-input" value={value.assignedSeatsDate ?? ""} onChange={event => onChange({ assignedSeatsDate: event.target.value })} /></label>
    <label><span className="field-label">Read at (Vienna time)</span>
      <input className="ui-input" placeholder="HH:MM" value={value.assignedSeatsTime ?? ""} onChange={event => onChange({ assignedSeatsTime: event.target.value })} /></label>
    <span id={hint} className="field-helper-text">As shown in the Microsoft 365 admin center. STYRIMP does not read it. Only partner administrators see it.</span>
    {error && <span role="alert" className="field-helper-text">{error}</span>}
  </fieldset>
}
