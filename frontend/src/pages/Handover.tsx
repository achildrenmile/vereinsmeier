import { NavLink, Route, Routes } from 'react-router-dom'
import EntriesTab from '../handover/EntriesTab'
import ListsTab from '../handover/ListsTab'
import SettingsTab from '../handover/SettingsTab'
import '../privacy/privacy.css'

/** What is entrusted to people and the handover when somebody leaves (UC-G-03). */
export default function Handover() {
  return (
    <div className="privacy">
      <div className="tabs" role="navigation" aria-label="Übergabe">
        <NavLink to="/uebergabe" end>Übergaben</NavLink>
        <NavLink to="/uebergabe/zugaenge">Anvertraut</NavLink>
        <NavLink to="/uebergabe/einstellungen">Einstellungen</NavLink>
      </div>
      <Routes>
        <Route index element={<ListsTab />} />
        <Route path="zugaenge" element={<EntriesTab />} />
        <Route path="einstellungen" element={<SettingsTab />} />
      </Routes>
    </div>
  )
}
