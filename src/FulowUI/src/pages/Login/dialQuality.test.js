import { describe, expect, it, vi } from 'vitest'
import { LEVELS, STILL, createGovernor, drawsInSoftware, firstLevel } from './dialQuality'

describe('firstLevel', () => {
  it('starts high on a strong device and lower on a weak one', () => {
    expect(firstLevel({ cores: 16, memory: 8 })).toBe(0)
    expect(firstLevel({ cores: 8, memory: 8, touch: true })).toBe(1)
    expect(firstLevel({ cores: 4, memory: 8 })).toBe(1)
    expect(firstLevel({ cores: 2, memory: 8 })).toBe(2)
    expect(firstLevel({ cores: 8, memory: 2 })).toBe(2)
  })

  it('does not know the device: assumes a strong one and lets the measuring correct it', () => {
    expect(firstLevel({ cores: undefined, memory: undefined })).toBe(0)
  })

  it('draws one picture without a graphics card, whatever was saved', () => {
    expect(firstLevel({ software: true, saved: '0' })).toBe(STILL)
  })

  it('goes on from the level of an earlier visit', () => {
    expect(firstLevel({ cores: 16, saved: '3' })).toBe(3)
    expect(firstLevel({ cores: 16, saved: String(STILL) })).toBe(STILL)
    expect(firstLevel({ cores: 16, saved: 'x' })).toBe(0)
    expect(firstLevel({ cores: 16, saved: '' })).toBe(0)
  })
})

describe('drawsInSoftware', () => {
  it('knows drivers without a graphics card', () => {
    expect(drawsInSoftware('ANGLE (Google, Vulkan 1.3.0 (SwiftShader Device (Subzero)), SwiftShader driver)')).toBe(true)
    expect(drawsInSoftware('ANGLE (Microsoft, Microsoft Basic Render Driver Direct3D11)')).toBe(true)
    expect(drawsInSoftware('ANGLE (Intel, Intel(R) UHD Graphics 620 Direct3D11)')).toBe(false)
    expect(drawsInSoftware(null)).toBe(false)
  })
})

describe('createGovernor', () => {
  const feed = (governor, ms, count, gap = LEVELS[0].gap) => { for (let i = 0; i < count; i++) governor.frame(ms, gap) }

  it('steps down on slow frames, once per run', () => {
    const slow = vi.fn(), governor = createGovernor(slow)
    feed(governor, 45, 28)
    expect(slow).toHaveBeenCalledTimes(1)
    expect(slow).toHaveBeenLastCalledWith(1)
    feed(governor, 45, 27)
    expect(slow).toHaveBeenCalledTimes(1)
  })

  it('takes two steps at once, and within two seconds, on very slow frames', () => {
    const slow = vi.fn(), governor = createGovernor(slow)
    feed(governor, 120, 14)
    expect(slow).toHaveBeenCalledTimes(1)
    expect(slow).toHaveBeenLastCalledWith(2)
  })

  it('leaves a normal screen and single long frames alone', () => {
    const slow = vi.fn(), governor = createGovernor(slow)
    for (let i = 0; i < 300; i++) governor.frame(i % 5 ? 16.7 : 220, 11)
    expect(slow).not.toHaveBeenCalled()
  })

  it('does not mistake the slower pace of a low level for slowness', () => {
    const slow = vi.fn(), governor = createGovernor(slow)
    feed(governor, 33, 200, LEVELS[3].gap)
    expect(slow).not.toHaveBeenCalled()
  })
})
