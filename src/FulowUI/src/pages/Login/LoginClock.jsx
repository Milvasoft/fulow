import { forwardRef, useEffect, useImperativeHandle, useRef, useState } from 'react'
import PropTypes from 'prop-types'
import { useTranslation } from 'react-i18next'
import { languageInfo, matchLanguage } from '../../i18n/languages'
import './LoginClock.css'

const FADE = 650

/**
 * The login page with the clock behind the form. It looks the same in the light and the dark theme.
 *
 * The clock is loaded after the form, so a slow connection or device shows the form first. `ref` gives the form what
 * the clock can do: `ripple` for a key, `dip` for an error, `wait` while the server is asked, `enter` after the
 * sign-in, which resolves when the next page may be shown behind the clock.
 */
const LoginClock = forwardRef(function LoginClock({ title, subtitle, children }, ref) {
  const { t, i18n } = useTranslation('login')
  const sky = useRef(null)
  const form = useRef(null)
  const canvas = useRef(null)
  const dial = useRef(null)
  const words = useRef([])
  const [entering, setEntering] = useState(false)

  const locale = languageInfo(matchLanguage(i18n.language) ?? 'en').intl
  const hello = t('hello')

  useEffect(() => {
    words.current = [locale, hello]
    dial.current?.words(locale, hello)
  }, [locale, hello])

  useEffect(() => {
    let active = true
    const surface = document.createElement('canvas')
    canvas.current = surface
    sky.current.append(surface)

    import('./clockDial')
      .then(({ createClockDial }) => {
        if (!active) return
        dial.current = createClockDial(surface, { formEdge: () => form.current?.getBoundingClientRect().left ?? innerWidth })
        dial.current.words(...words.current)
      })
      .catch(() => { /* the form works without the clock */ })

    return () => {
      active = false
      // After the sign-in the clock outlives this page, until it has faded.
      if (canvas.current !== surface) return
      dial.current?.stop()
      dial.current = null
      surface.remove()
    }
  }, [])

  useImperativeHandle(ref, () => ({
    ripple: () => dial.current?.ripple(0.85),
    dip: () => dial.current?.dip(),
    wait: on => dial.current?.wait(on),
    enter: async (name) => {
      const clock = dial.current, surface = canvas.current
      if (!clock || matchMedia('(prefers-reduced-motion: reduce)').matches) return

      setEntering(true)
      // The next page is most often this one: fetched now, it is there when the clock opens.
      import('../Dashboard/Dashboard').catch(() => { /* fetched again by the route */ })
      await clock.enter(name)

      canvas.current = null
      surface.className = 'login-clock-leaving'
      document.body.append(surface)

      // The fade runs in CSS, so it stays even while the next page is being built.
      requestAnimationFrame(() => requestAnimationFrame(() => surface.classList.add('is-gone')))
      setTimeout(() => { clock.stop(); surface.remove() }, FADE + 250)
    },
  }), [])

  return (
    <div className={`login-clock${entering ? ' is-entering' : ''}`} data-theme="dark">
      <div ref={sky} className="login-clock-sky" aria-hidden="true" />

      <header className="login-clock-brand">
        <svg viewBox="0 0 144 96" role="img" aria-label={t('logoAlt')}>
          <path d="M47.79 68.80A18.69 18.69 0 0 1 68.80 47.79L48.21 27.20A18.69 18.69 0 0 1 27.20 48.21Z" fill="currentColor" />
          <rect x="0" y="48" width="48" height="48" rx="4.8" fill="currentColor" />
          <circle cx="72" cy="24" r="24" fill="currentColor" />
          <circle cx="120" cy="72" r="24" fill="#6BA3BE" />
        </svg>
        <div>
          <h1>{title}</h1>
          <p>{subtitle}</p>
        </div>
      </header>

      <main className="login-clock-side">
        <div ref={form} className="login-clock-form" data-clock-form>{children}</div>
      </main>
    </div>
  )
})

LoginClock.propTypes = {
  title: PropTypes.string,
  subtitle: PropTypes.string,
  children: PropTypes.node,
}

export default LoginClock
