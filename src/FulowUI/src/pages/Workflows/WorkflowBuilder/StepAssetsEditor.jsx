import { useEffect, useState } from 'react'
import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import Icon from '../../../components/Icon'
import InfoTip from '../../../components/InfoTip'
import { ChipInput } from '../../../components/JobDataForm/fields'
import '../../../components/JobDataForm/JobDataForm.css'
import workflowService from '../../../services/workflowService'
import { isAssetKey } from '../eventTriggers'
import { MAX_STEP_ASSETS, stepAssetsWith } from './stepAssets'

// The keys the project already knows, read once per page: the same list serves every step.
let knownKeys = null

function useKnownAssetKeys() {
  const [keys, setKeys] = useState(knownKeys ?? [])

  useEffect(() => {
    if (knownKeys) return undefined

    let active = true

    workflowService.getAssets()
      .then(r => { knownKeys = (r?.data ?? []).map(a => a.key); if (active) setKeys(knownKeys) })
      .catch(() => {})

    return () => { active = false }
  }, [])

  return keys
}

/**
 * The data assets a step reads and writes. When a step that writes assets completes, Fulow records a materialization of
 * each; asset triggers and the lineage on the Assets page read them.
 */
function StepAssetsEditor({ assets, onChange, suggestedWrite = null }) {
  const { t } = useTranslation('builder')
  const known = useKnownAssetKeys()

  const check = (list) => (key) => {
    if (!isAssetKey(key)) return t('assets.invalid', { key })
    if ((list ?? []).length >= MAX_STEP_ASSETS) return t('assets.tooMany', { max: MAX_STEP_ASSETS })

    return null
  }

  return (
    <div className="wfb-assets" data-tour="builder.step-assets" role="group" aria-label={t('assets.title')}>
      <span className="wfb-assets-title"><InfoTip text={t('assets.hint')} />{t('assets.title')}</span>
      <div className="wfb-field">
        <label htmlFor="wfbAssetReads"><InfoTip text={t('assets.readsHint')} />{t('assets.reads')}</label>
        <ChipInput id="wfbAssetReads" value={assets?.reads ?? []} placeholder="raw.orders" suggestions={known} validate={check(assets?.reads)}
          onChange={v => onChange(stepAssetsWith(assets, 'reads', v))} />
      </div>
      <div className="wfb-field">
        <label htmlFor="wfbAssetWrites"><InfoTip text={t('assets.writesHint')} />{t('assets.writes')}</label>
        <ChipInput id="wfbAssetWrites" value={assets?.writes ?? []} placeholder="dwh.mart.daily_sales" suggestions={known} validate={check(assets?.writes)}
          onChange={v => onChange(stepAssetsWith(assets, 'writes', v))} />
        {suggestedWrite && !(assets?.writes ?? []).includes(suggestedWrite) && (assets?.writes ?? []).length < MAX_STEP_ASSETS && (
          <button type="button" className="wfb-assets-suggest" data-tour="builder.step-assets-suggest"
            title={t('assets.suggestHint')}
            onClick={() => onChange(stepAssetsWith(assets, 'writes', [...(assets?.writes ?? []), suggestedWrite]))}>
            <Icon name="add" size={14} />{t('assets.suggest', { key: suggestedWrite })}
          </button>
        )}
      </div>
    </div>
  )
}

StepAssetsEditor.propTypes = {
  assets: PropTypes.shape({ reads: PropTypes.arrayOf(PropTypes.string), writes: PropTypes.arrayOf(PropTypes.string) }),
  onChange: PropTypes.func.isRequired,
  suggestedWrite: PropTypes.string,
}

export default StepAssetsEditor
