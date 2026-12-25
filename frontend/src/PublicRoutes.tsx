import { createRoutesFromElements, matchRoutes, renderMatches, Route } from 'react-router-dom'
import Application from './pages/Application'
import CompleteData from './pages/CompleteData'
import ConfirmApplication from './pages/ConfirmApplication'
import PrivacyInformation, { PrivacyInformationVersion } from './pages/PrivacyInformation'
import StopMails from './pages/StopMails'

/**
 * The pages without login. Every page listed here needs a help article with `roles: [oeffentlich]`
 * (`npm run check:help`) and is part of the layout test (`npm run test:layout`).
 */
const routes = (club: string) => createRoutesFromElements(<>
  <Route path="/antrag" element={<Application club={club} />} />
  <Route path="/antrag/bestaetigen" element={<ConfirmApplication />} />
  <Route path="/datenschutzinformation" element={<PrivacyInformation club={club} />} />
  <Route path="/datenschutzinformation/:number" element={<PrivacyInformationVersion club={club} />} />
  <Route path="/meine-angaben" element={<CompleteData />} />
  <Route path="/abmelden" element={<StopMails club={club} />} />
</>)

/** The public page for this address, or null if the address needs a login. */
export function publicPage(club: string, pathname: string) {
  const matches = matchRoutes(routes(club), pathname)
  if (!matches) return null
  const number = matches[0].params.number
  return number !== undefined && !/^\d+$/.test(number) ? null : renderMatches(matches)
}
