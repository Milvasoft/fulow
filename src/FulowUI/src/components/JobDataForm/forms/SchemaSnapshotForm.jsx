import { useEffect, useId, useState } from 'react'
import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import InfoTip from '../../InfoTip'
import SecretPicker from '../../SecretPicker'
import secretService from '../../../services/secretService'
import { getAt, setAt } from '../jobDataModel'
import { ChipInput, Field, FieldGrid, JsonValueField, NumberInput, Section, Segmented, Switch, TextInput } from '../fields'
import { EnumOrText, Note, OtherSettings } from './workerFormParts'
import { enumOf, matchOption } from './workerFormUtils'

const PROVIDERS = ['PostgreSql', 'SqlServer', 'MySql']
const SECRET_REFERENCE = /^\{\{\s*secret:([^}]+?)\s*\}\}$/

const DRAWN = ['connectionName', 'connectionString', 'provider', 'snapshotKey', 'includeSchemas', 'excludeSchemas', 'includeTables', 'excludeTables',
  'includeStatistics', 'includeDefinitions', 'save', 'includeSnapshot', 'failOnBreaking', 'maxChanges', 'timeoutSeconds', 'compareTo']

/** A label with its explanation in an "i" before it. */
const Hinted = ({ text, children }) => <><InfoTip text={text} />{children}</>

Hinted.propTypes = { text: PropTypes.string.isRequired, children: PropTypes.node }

/**
 * Job data form of the SQL worker's SchemaSnapshotJob: the connection, the key the snapshot is kept under, which schemas
 * and tables it covers, and what it captures, stores and returns.
 */
function SchemaSnapshotForm({ schema, data, onChange, disabled = false }) {
  const { t } = useTranslation('workerForms')
  const ids = { connection: useId(), secret: useId(), key: useId(), includeSchemas: useId(), excludeSchemas: useId(), includeTables: useId(), excludeTables: useId(), maxChanges: useId(), timeout: useId(), compareTo: useId() }

  const set = (name, value) => onChange(setAt(data, name, value))

  const connectionString = getAt(data, 'connectionString')
  const [source, setSource] = useState(() => (connectionString && !getAt(data, 'connectionName') ? 'secret' : 'worker'))
  const [secretNames, setSecretNames] = useState([])

  useEffect(() => {
    if (source !== 'secret') return undefined
    let alive = true

    secretService.getAll()
      .then(r => { if (alive) setSecretNames((r?.data?.data || r?.data || []).map(s => s.name)) })
      .catch(() => { if (alive) setSecretNames(null) })

    return () => { alive = false }
  }, [source])

  const pickSource = (next) => {
    setSource(next)
    onChange(next === 'secret'
      ? setAt(data, 'connectionName', undefined)
      : setAt(setAt(data, 'connectionString', undefined), 'provider', undefined))
  }

  const secretName = typeof connectionString === 'string' ? (connectionString.match(SECRET_REFERENCE)?.[1] ?? connectionString) : ''
  const providerList = enumOf(schema, 'provider')
  const providers = providerList.length > 0 ? providerList : PROVIDERS
  const connections = enumOf(schema, 'connectionName')

  const list = (name) => (Array.isArray(getAt(data, name)) ? getAt(data, name) : undefined)
  const number = (name) => (typeof getAt(data, name) === 'number' ? getAt(data, name) : undefined)
  const flag = (name, fallback = false) => (typeof getAt(data, name) === 'boolean' ? getAt(data, name) : fallback)

  const scoped = ['includeSchemas', 'excludeSchemas', 'includeTables', 'excludeTables'].reduce((n, name) => n + (list(name)?.length ?? 0), 0)
  const advancedSet = number('maxChanges') > 0 || number('timeoutSeconds') > 0 || getAt(data, 'compareTo') !== undefined

  return (
    <div className="sqlf">
      <Field label={<Hinted text={t('sql.sourceHint')}>{t('sql.source')}</Hinted>}>
        <Segmented
          value={source}
          onChange={pickSource}
          options={[{ value: 'worker', label: t('sql.sourceWorker'), icon: 'dns' }, { value: 'secret', label: t('sql.sourceSecret'), icon: 'key' }]}
          disabled={disabled}
          ariaLabel={t('sql.source')}
        />
      </Field>

      {source === 'secret' ? (
        <div className="sqlf-top">
          <Field label={<Hinted text={t('sql.secretHint')}>{t('sql.secret')}</Hinted>} required htmlFor={ids.secret}>
            <SecretPicker
              id={ids.secret}
              value={secretName}
              onChange={(name) => set('connectionString', name ? `{{secret:${name}}}` : undefined)}
              names={secretNames}
              onNamesChange={setSecretNames}
              emptyLabel={t('sql.pickSecret')}
              suggestedName="database-connection"
              placeholder="orders-db"
            />
          </Field>
          <Field label={t('sql.provider')} required>
            <Segmented
              value={matchOption(getAt(data, 'provider'), providers, '')}
              onChange={(v) => set('provider', v)}
              options={providers.map(v => ({ value: v, label: t(`sql.providers.${v}`, { defaultValue: v }) }))}
              disabled={disabled}
              ariaLabel={t('sql.provider')}
            />
          </Field>
        </div>
      ) : (
        <Field label={<Hinted text={t('sql.connectionFreeHint')}>{t('sql.connection')}</Hinted>} required htmlFor={ids.connection}>
          <EnumOrText
            id={ids.connection}
            options={connections}
            value={getAt(data, 'connectionName')}
            onChange={(v) => set('connectionName', v)}
            placeholder={connections.length > 0 ? t('sql.pickConnection') : t('sql.connectionPlaceholder')}
            disabled={disabled}
            ariaLabel={t('sql.connection')}
          />
        </Field>
      )}

      <Field label={<Hinted text={t('schema.keyHint')}>{t('schema.key')}</Hinted>} htmlFor={ids.key}>
        <TextInput id={ids.key} value={getAt(data, 'snapshotKey')} onChange={(v) => set('snapshotKey', v)} placeholder={t('schema.keyPlaceholder')} disabled={disabled} mono />
      </Field>

      <Section
        title={t('schema.scope')}
        icon="filter_alt"
        defaultOpen={scoped > 0}
        hint={t('schema.scopeHint')}
        badge={scoped > 0 ? <span className="jdf-tab-count">{scoped}</span> : null}
      >
        <FieldGrid>
          <Field label={<Hinted text={t('schema.includeSchemasHint')}>{t('schema.includeSchemas')}</Hinted>} htmlFor={ids.includeSchemas}>
            <ChipInput id={ids.includeSchemas} value={list('includeSchemas')} onChange={(v) => set('includeSchemas', v)} placeholder="dbo, sales*" disabled={disabled} />
          </Field>
          <Field label={<Hinted text={t('schema.excludeSchemasHint')}>{t('schema.excludeSchemas')}</Hinted>} htmlFor={ids.excludeSchemas}>
            <ChipInput id={ids.excludeSchemas} value={list('excludeSchemas')} onChange={(v) => set('excludeSchemas', v)} placeholder="staging" disabled={disabled} />
          </Field>
          <Field label={<Hinted text={t('schema.includeTablesHint')}>{t('schema.includeTables')}</Hinted>} htmlFor={ids.includeTables}>
            <ChipInput id={ids.includeTables} value={list('includeTables')} onChange={(v) => set('includeTables', v)} placeholder="dbo.Orders, Invoice*" disabled={disabled} />
          </Field>
          <Field label={<Hinted text={t('schema.excludeTablesHint')}>{t('schema.excludeTables')}</Hinted>} htmlFor={ids.excludeTables}>
            <ChipInput id={ids.excludeTables} value={list('excludeTables')} onChange={(v) => set('excludeTables', v)} placeholder="tmp_*, *.__EFMigrationsHistory" disabled={disabled} />
          </Field>
        </FieldGrid>
      </Section>

      <Section title={t('schema.capture')} icon="checklist" hint={t('schema.captureHint')}>
        <Switch checked={flag('save', true)} onChange={(v) => set('save', v)} label={<Hinted text={t('schema.saveHint')}>{t('schema.save')}</Hinted>} disabled={disabled} />
        <Switch checked={flag('failOnBreaking')} onChange={(v) => set('failOnBreaking', v ? true : undefined)} label={<Hinted text={t('schema.failOnBreakingHint')}>{t('schema.failOnBreaking')}</Hinted>} disabled={disabled} />
        <Switch checked={flag('includeStatistics')} onChange={(v) => set('includeStatistics', v ? true : undefined)} label={<Hinted text={t('schema.statisticsHint')}>{t('schema.statistics')}</Hinted>} disabled={disabled} />
        <Switch checked={flag('includeDefinitions')} onChange={(v) => set('includeDefinitions', v ? true : undefined)} label={<Hinted text={t('schema.definitionsHint')}>{t('schema.definitions')}</Hinted>} disabled={disabled} />
        <Switch checked={flag('includeSnapshot')} onChange={(v) => set('includeSnapshot', v ? true : undefined)} label={<Hinted text={t('schema.includeSnapshotHint')}>{t('schema.includeSnapshot')}</Hinted>} disabled={disabled} />
        <Note>{t('schema.storeNote')}</Note>
      </Section>

      <Section title={t('schema.advanced')} icon="tune" defaultOpen={advancedSet} hint={t('schema.advancedHint')}>
        <FieldGrid>
          <Field label={<Hinted text={t('schema.maxChangesHint')}>{t('schema.maxChanges')}</Hinted>} htmlFor={ids.maxChanges}>
            <NumberInput id={ids.maxChanges} value={number('maxChanges')} onChange={(v) => set('maxChanges', v)} integer min={0} placeholder="500" disabled={disabled} />
          </Field>
          <Field label={<Hinted text={t('sql.timeoutHint')}>{t('sql.timeout')}</Hinted>} htmlFor={ids.timeout}>
            <NumberInput id={ids.timeout} value={number('timeoutSeconds')} onChange={(v) => set('timeoutSeconds', v)} integer min={0} placeholder={t('sql.timeoutPlaceholder')} suffix="s" disabled={disabled} />
          </Field>
        </FieldGrid>
        <Field label={<Hinted text={t('schema.compareToHint')}>{t('schema.compareTo')}</Hinted>} htmlFor={ids.compareTo}>
          <JsonValueField id={ids.compareTo} value={getAt(data, 'compareTo')} onChange={(v) => set('compareTo', v)} disabled={disabled} ariaLabel={t('schema.compareTo')} minHeight={90} />
        </Field>
      </Section>

      <OtherSettings schema={schema} data={data} onChange={onChange} disabled={disabled} drawn={DRAWN} />
    </div>
  )
}

SchemaSnapshotForm.propTypes = {
  schema: PropTypes.object.isRequired,
  data: PropTypes.object.isRequired,
  onChange: PropTypes.func.isRequired,
  disabled: PropTypes.bool,
}

export default SchemaSnapshotForm
