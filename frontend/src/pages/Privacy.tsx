import { Navigate, NavLink, Route, Routes } from 'react-router-dom'
import BreachesTab from '../privacy/BreachesTab'
import ContactTab from '../privacy/ContactTab'
import InformationTab from '../privacy/InformationTab'
import ReviewTab from '../privacy/ReviewTab'
import ProcessorsTab from '../privacy/ProcessorsTab'
import RecordTab from '../privacy/RecordTab'
import RequestsTab, { RequestDetail } from '../privacy/RequestsTab'
import '../governance/governance.css'
import '../privacy/privacy.css'

const tabs: [string, string][] = [
  ['verzeichnis', 'Verzeichnis'], ['dienstleister', 'Dienstleister'], ['anfragen', 'Anfragen'], ['vorfaelle', 'Datenpannen'],
  ['information', 'Information und Einwilligungen'], ['pruefung', 'Jahresprüfung'], ['kontakt', 'Kontakt'],
]

/** Data protection (UC-P-01 to UC-P-05). The Kassier sees only the breach register. */
export default function Privacy({ praesidium }: { praesidium: boolean }) {
  return (
    <div className="privacy">
      {praesidium && <div className="tabs" role="navigation" aria-label="Datenschutz">
        {tabs.map(([to, label]) => <NavLink key={to} to={`/datenschutz/${to}`}>{label}</NavLink>)}
      </div>}
      <Routes>
        <Route path="vorfaelle" element={<BreachesTab />} />
        {praesidium && <>
          <Route path="verzeichnis" element={<RecordTab />} />
          <Route path="dienstleister" element={<ProcessorsTab />} />
          <Route path="anfragen" element={<RequestsTab />} />
          <Route path="anfragen/:id" element={<RequestDetail />} />
          <Route path="information" element={<InformationTab />} />
          <Route path="pruefung" element={<ReviewTab />} />
          <Route path="kontakt" element={<ContactTab />} />
        </>}
        <Route path="*" element={<Navigate replace to={praesidium ? '/datenschutz/verzeichnis' : '/datenschutz/vorfaelle'} />} />
      </Routes>
    </div>
  )
}
