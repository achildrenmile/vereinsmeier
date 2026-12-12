import { NavLink, Route, Routes } from 'react-router-dom'
import ReportsTab from '../offices/ReportsTab'
import TermsTab from '../offices/TermsTab'
import '../privacy/privacy.css'

/** Functions of the Präsidium and reports to the authority (UC-G-01, UC-G-02). */
export default function Offices() {
  return (
    <div className="privacy">
      <div className="tabs" role="navigation" aria-label="Funktionen und Meldungen">
        <NavLink to="/funktionen" end>Funktionen</NavLink>
        <NavLink to="/funktionen/meldungen">Meldungen</NavLink>
      </div>
      <Routes>
        <Route index element={<TermsTab />} />
        <Route path="meldungen" element={<ReportsTab />} />
      </Routes>
    </div>
  )
}
