import { changeRight } from "@/lib/access-requests"
import styles from "./ChangeGrant.module.css"

/** The extra right of a person who signs in with their own organisation's account. It never includes a role. */
export default function ChangeGrant({ checked, onChange }: { checked: boolean; onChange: (value: boolean) => void }) {
  return <div className={styles.grant}>
    <label className={styles.row}>
      <span><b>{changeRight.label}</b><small id="change-right-help">{changeRight.detail}</small></span>
      <input className="customers-switch" type="checkbox" role="switch" checked={checked} aria-describedby="change-right-help"
        onChange={event => onChange(event.target.checked)} />
    </label>
  </div>
}
