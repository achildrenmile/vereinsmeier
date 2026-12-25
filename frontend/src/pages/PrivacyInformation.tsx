import { useParams } from 'react-router-dom'
import { date, publicRequest } from '../api'
import type { Information } from '../privacy/model'
import { ErrorBox, LegalLinks, BrandGroup, useLoad } from '../ui'
import '../privacy/privacy.css'

/** Public privacy information (no login), the current or a given version. */
export default function PrivacyInformation({ club, number }: { club: string; number?: string }) {
  const [info, error] = useLoad(() => publicRequest<Information>('GET', `/api/privacy-information${number ? `/${number}` : ''}`), [number])
  return (
    <>
      <section className="narrow card">
        <BrandGroup big />
        <h1>Datenschutzinformation {club}</h1>
        <ErrorBox error={error} />
        {info && <>
          <p className="muted">Version {info.number} vom {date(info.publishedOn)}{number && <>. <a href="/datenschutzinformation">Aktuelle Version</a></>}</p>
          <div className="legal-text">{info.text}</div>
        </>}
      </section>
      <LegalLinks />
    </>
  )
}

/** A given version, taken from the address. */
export const PrivacyInformationVersion = ({ club }: { club: string }) => <PrivacyInformation club={club} number={useParams().number} />
