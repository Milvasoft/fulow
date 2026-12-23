import { useEffect, useState } from 'react'
import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import { t as translate } from '../../i18n'
import Icon from '../../components/Icon'
import { SkeletonCard } from '../../components/Skeleton'
import settingsService from '../../services/settingsService'
import { useBranding } from '../../contexts/BrandingContext'
import { getApiErrorMessage } from '../../utils/errorUtils'
import { reportToTour } from '../../utils/tour'
import { userCan } from '../../utils/permissions'
import { SettingsActions } from './SettingsHubParts'
import './Settings.css'

const EMPTY = { title: '', subtitle: '', loginPage: 'clock' }

const LOGIN_PAGES = ['clock', 'classic']

/** A small drawing of a login page, so that the choice is seen and not only read. */
function LoginPagePicture({ page }) {
  if (page === 'classic') {
    return (
      <svg className="login-look-picture is-classic" viewBox="0 0 160 90" aria-hidden="true">
        <rect className="card" x="34" y="17" width="92" height="56" rx="4" />
        <path className="brand" d="M38 17h28v56H38a4 4 0 0 1-4-4V21a4 4 0 0 1 4-4Z" />
        <rect className="line" x="74" y="28" width="26" height="4" rx="2" />
        <rect className="field" x="74" y="38" width="44" height="6" rx="2" />
        <rect className="field" x="74" y="48" width="44" height="6" rx="2" />
        <rect className="brand" x="74" y="59" width="44" height="6" rx="2" />
      </svg>
    )
  }

  return (
    <svg className="login-look-picture is-clock" viewBox="0 0 160 90" aria-hidden="true">
      {[0, 1, 2, 3, 4].map(i => <ellipse key={i} cx="52" cy="50" rx={25 + i * 8} ry={16 + i * 5.2} strokeOpacity={1 - i * 0.18} />)}
      <path className="hand" d="M60 65l10 21" />
      <rect className="time" x="40" y="46" width="24" height="7" rx="2" />
      <rect className="time" x="112" y="26" width="26" height="4" rx="2" />
      <rect className="field" x="112" y="37" width="38" height="6" rx="2" />
      <rect className="field" x="112" y="47" width="38" height="6" rx="2" />
      <rect className="button" x="112" y="58" width="38" height="6" rx="2" />
    </svg>
  )
}

LoginPagePicture.propTypes = { page: PropTypes.string.isRequired }

/**
 * The product name in the tab, the sidebar and on the login page, and which login page is used. The logo and
 * favicon are static files and set from configuration, so they are not here.
 */
function BrandingSettings() {
  const { t } = useTranslation('settings')
  const { refresh: refreshBranding } = useBranding()
  const canEdit = userCan('SystemAdministration.Update')

  const [saved, setSaved] = useState(EMPTY)
  const [form, setForm] = useState(EMPTY)
  const [loading, setLoading] = useState(true)
  const [saving, setSaving] = useState(false)
  const [error, setError] = useState(null)
  const [result, setResult] = useState(null)

  useEffect(() => {
    let cancelled = false

    settingsService.getSettings()
      .then(data => {
        if (cancelled) return
        const branding = { title: data?.branding?.title || '', subtitle: data?.branding?.subtitle || '', loginPage: data?.branding?.loginPage || 'clock' }
        setSaved(branding)
        setForm(branding)
      })
      .catch(err => { if (!cancelled) setError(getApiErrorMessage(err, translate('settings:branding.loadFailed'))) })
      .finally(() => { if (!cancelled) setLoading(false) })

    return () => { cancelled = true }
  }, [])

  const dirty = form.title !== saved.title || form.subtitle !== saved.subtitle || form.loginPage !== saved.loginPage
  const busy = loading || saving

  const setField = (field, value) => {
    setForm(prev => ({ ...prev, [field]: value }))
    setResult(null)
  }

  const handleCancel = () => {
    setForm(saved)
    setError(null)
    setResult(null)
  }

  async function handleSubmit(e) {
    e?.preventDefault()
    setSaving(true)
    setError(null)
    setResult(null)

    try {
      const branding = { title: form.title.trim(), subtitle: form.subtitle.trim(), loginPage: form.loginPage }

      // Only the branding section is sent; the alert rules stay as they are.
      await settingsService.updateSettings({ branding })
      await refreshBranding()
      setSaved(branding)
      setForm(branding)
      reportToTour('branding saved')
      setResult(t('branding.saved'))
    } catch (err) {
      setError(getApiErrorMessage(err, t('branding.saveFailed')))
    } finally {
      setSaving(false)
    }
  }

  if (loading) return <SkeletonCard lines={4} />

  return (
    <form id="branding-form" data-tour-scope="branding.form" className="settings-hub-cards" onSubmit={handleSubmit}>
      {canEdit && (
        <SettingsActions>
          <button type="button" className="ds-btn-secondary" onClick={handleCancel} disabled={!dirty || busy}>{t('common:actions.cancel')}</button>
          <button type="submit" form="branding-form" data-tour="branding.save" className="ds-btn-primary" disabled={!dirty || busy}>
            {saving ? <><Icon name="progress_activity" size={18} className="settings-spin" /> {t('common:state.saving')}</> : t('common:actions.saveChanges')}
          </button>
        </SettingsActions>
      )}

      <section className="settings-hub-card">
        <div className="settings-hub-card-head">
          <h3>{t('branding.name.title')}</h3>
          <p>{t('branding.name.subtitle')}</p>
        </div>

        <div className="settings-hub-grid">
          <div className="settings-field">
            <label htmlFor="brandingTitle">{t('branding.fields.title')}</label>
            <input id="brandingTitle" type="text" value={form.title} maxLength={100} placeholder="Fulow"
              onChange={(e) => setField('title', e.target.value)} disabled={busy || !canEdit} />
          </div>

          <div className="settings-field">
            <label htmlFor="brandingSubtitle">{t('branding.fields.subtitle')}</label>
            <input id="brandingSubtitle" type="text" value={form.subtitle} maxLength={200} placeholder="Job Scheduler & Workflow Engine"
              onChange={(e) => setField('subtitle', e.target.value)} disabled={busy || !canEdit} />
          </div>
        </div>
      </section>

      <section className="settings-hub-card">
        <div className="settings-hub-card-head">
          <h3>{t('branding.preview.title')}</h3>
          <p>{t('branding.preview.subtitle')}</p>
        </div>

        <div className="branding-preview">
          <img src={`${import.meta.env.BASE_URL}logo.png`} alt="" className="branding-preview-logo" />
          <div className="branding-preview-text">
            <strong>{form.title.trim() || 'Fulow'}</strong>
            <span>{form.subtitle.trim() || 'Job Scheduler & Workflow Engine'}</span>
          </div>
        </div>
      </section>

      <section className="settings-hub-card">
        <div className="settings-hub-card-head">
          <h3 id="brandingLoginPage">{t('branding.loginPage.title')}</h3>
          <p>{t('branding.loginPage.subtitle')}</p>
        </div>

        <div className="login-look" role="radiogroup" aria-labelledby="brandingLoginPage" data-tour="branding.login-page">
          {LOGIN_PAGES.map(page => (
            <label key={page} className="login-look-item">
              <input type="radio" name="loginPage" value={page} checked={form.loginPage === page}
                onChange={() => setField('loginPage', page)} disabled={busy || !canEdit} />
              <LoginPagePicture page={page} />
              <b>{t(`branding.loginPage.${page}`)}</b>
              <small>{t(`branding.loginPage.${page}Hint`)}</small>
            </label>
          ))}
        </div>
      </section>

      {!canEdit && (
        <p className="settings-hint">{t('branding.readOnly')}</p>
      )}

      {error && (
        <div className="settings-result settings-result--error" role="alert">
          <Icon name="error" size={18} />
          <span>{error}</span>
        </div>
      )}

      {result && !error && (
        <div className="settings-result settings-result--success" role="status">
          <Icon name="check_circle" size={18} />
          <span>{result}</span>
        </div>
      )}
    </form>
  )
}

export default BrandingSettings
