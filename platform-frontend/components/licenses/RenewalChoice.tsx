"use client"

import { useId } from "react"
import { renewalChoice, renewalDay, renewalPromise } from "@/lib/renewal-requests"
import type { LicenseSubscriptionSummaryItem } from "@/types/customers"
import type { LicenseBasketDraft } from "./LicenseWorkbench"

type Props = {
  audience: "admin" | "customer"
  draft: Pick<LicenseBasketDraft, "title" | "actionType" | "requestedQuantity" | "timing">
  item?: LicenseSubscriptionSummaryItem
  disabled?: boolean
  onChange: (timing: "now" | "renewal") => void
}

/** Now or at the next renewal, for fewer seats and for the end of a subscription. More seats can only happen now. */
export function RenewalChoice({ audience, draft, item, disabled, onChange }: Props) {
  const name = useId()
  const choice = renewalChoice(draft.actionType, draft.requestedQuantity, item, draft.timing)
  if (!choice.offered) return choice.reason ? <p className="license-console-muted-copy" role="note">{choice.reason}</p> : null
  const options = [
    { key: "now", checked: !choice.atRenewal, label: "Now", help: null },
    { key: "renewal", checked: choice.atRenewal, label: `At renewal on ${renewalDay(choice.date)}`, help: renewalPromise(audience === "admin") },
  ] as const
  return <fieldset className="quick-upload-identity" disabled={disabled}>
    <legend className="field-label">When should it happen?<span className="sr-only"> {draft.title}</span></legend>
    {options.map(option => <label key={option.key} className={option.checked ? "quick-upload-radio is-active" : "quick-upload-radio"}>
      <input type="radio" name={name} value={option.key} checked={option.checked} onChange={() => onChange(option.key)} />
      <span>{option.label}{option.help && <span className="field-helper-text">{option.help}</span>}</span>
    </label>)}
  </fieldset>
}
