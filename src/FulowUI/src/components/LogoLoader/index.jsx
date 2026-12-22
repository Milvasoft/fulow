import { useEffect, useRef, useState } from 'react'
import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import './LogoLoader.css'

/*
 * The player and the drawings are fetched the first time something is loading. Until they are here (and when they
 * cannot be fetched, or the user asked for less motion) the still logo below is shown: it is the animation's first
 * frame, so the change is not seen.
 */
let player = null
const loadPlayer = () => {
  player ??= Promise.all([
    import('lottie-web/build/player/lottie_light'),
    import('./logo.json'),
    import('./logo-compact.json'),
  ]).then(([lottie, full, compact]) => ({ lottie: lottie.default, full: full.default, compact: compact.default }))
    .catch((error) => {
      player = null
      throw error
    })

  return player
}

function StillLogo() {
  return (
    <svg viewBox="0 0 256 112">
      <g className="fulow-ink">
        <path d="M54.95 72.98A14.44 14.44 0 0 1 72.98 54.95L57.05 39.02A14.44 14.44 0 0 1 39.02 57.05Z" />
        <path d="M87.02 54.95A14.44 14.44 0 0 1 105.05 72.98L120.98 57.05A14.44 14.44 0 0 1 102.95 39.02Z" />
        <path d="M150.95 72.98A14.44 14.44 0 0 1 168.98 54.95L153.05 39.02A14.44 14.44 0 0 1 135.02 57.05Z" />
        <rect x="8" y="56" width="48" height="48" rx="4.8" />
        <circle cx="80" cy="32" r="24" />
        <circle cx="128" cy="80" r="24" />
        <circle cx="176" cy="32" r="24" />
      </g>
      <circle className="fulow-dot" cx="224" cy="80" r="24" />
    </svg>
  )
}

/** The three-part mark: the full one is not readable under 48 px. */
function StillCompactLogo() {
  return (
    <svg viewBox="0 0 160 112">
      <g className="fulow-ink">
        <path d="M55.79 76.80A18.69 18.69 0 0 1 76.80 55.79L56.21 35.20A18.69 18.69 0 0 1 35.20 56.21Z" />
        <rect x="8" y="56" width="48" height="48" rx="4.8" />
        <circle cx="80" cy="32" r="24" />
      </g>
      <circle className="fulow-dot" cx="128" cy="80" r="24" />
    </svg>
  )
}

/**
 * The animated Fulow logo, shown while something loads.
 *
 * - `page`: alone in the middle of an empty page or canvas; the label is for screen readers only.
 * - `panel`: in a card, dialog or tab, with the label under it.
 * - `inline`: a line of text, with the compact mark before the label.
 *
 * Tables and detail pages keep their skeletons, and buttons their small spinner. Pages for visitors (public forms,
 * chats and apps) do not use it: they belong to whoever published them.
 */
export default function LogoLoader({ size = 'panel', label, className = '' }) {
  const { t } = useTranslation('common')
  const stage = useRef(null)
  const [playing, setPlaying] = useState(false)
  const compact = size === 'inline'
  const text = label ?? t('state.loading')

  useEffect(() => {
    if (window.matchMedia?.('(prefers-reduced-motion: reduce)').matches) return undefined

    let animation = null
    let active = true

    loadPlayer().then((loaded) => {
      if (!active || !stage.current) return

      animation = loaded.lottie.loadAnimation({
        container: stage.current,
        renderer: 'svg',
        loop: true,
        autoplay: true,
        // The player writes into the object it is given.
        animationData: structuredClone(compact ? loaded.compact : loaded.full),
      })
      setPlaying(true)
    }).catch(() => { /* The still logo stays. */ })

    return () => {
      active = false
      animation?.destroy()
    }
  }, [compact])

  return (
    <div className={`logo-loader logo-loader--${size} ${className}`.trimEnd()} role="status">
      <span className="logo-loader-mark" aria-hidden="true">
        {!playing && (compact ? <StillCompactLogo /> : <StillLogo />)}
        <span ref={stage} className="logo-loader-stage" hidden={!playing} />
      </span>
      <span className={size === 'page' ? 'logo-loader-sr' : 'logo-loader-label'}>{text}</span>
    </div>
  )
}

LogoLoader.propTypes = {
  size: PropTypes.oneOf(['page', 'panel', 'inline']),
  label: PropTypes.string,
  className: PropTypes.string,
}
