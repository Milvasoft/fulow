import { describe, expect, it } from 'vitest'
import { loginStage } from './loginStage'

describe('loginStage', () => {
  it('follows the form', () => {
    expect(loginStage({})).toBe('idle')
    expect(loginStage({ username: '  ' })).toBe('idle')
    expect(loginStage({ username: 'ada' })).toBe('user')
    expect(loginStage({ username: 'ada', password: 'x' })).toBe('secret')
    expect(loginStage({ username: 'ada', password: 'x', loading: true })).toBe('running')
  })

  it('does not count a password without a username', () => {
    expect(loginStage({ password: 'x' })).toBe('idle')
  })

  it('counts both fields when the browser filled them, and when only the code is missing', () => {
    expect(loginStage({ autofilled: true })).toBe('secret')
    expect(loginStage({ codeNeeded: true })).toBe('secret')
  })
})
