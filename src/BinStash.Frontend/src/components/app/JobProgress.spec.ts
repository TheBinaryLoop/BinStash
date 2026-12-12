import { mount } from '@vue/test-utils'
import { ref } from 'vue'
import { describe, expect, it, vi } from 'vitest'

import JobProgress from './JobProgress.vue'
import type { BackgroundJobSummaryFragment } from '@/graphql/generated'

/**
 * A finished verify has to say what to do next: how many catalogue rows it removed (so a
 * republish repairs the store), and — when it completed with only warnings — not call its buckets
 * "failed". The subscription is mocked because a finished job never opens one.
 */
vi.mock('@/composables/useGraphql', () => ({
  useSubscription: () => ({ result: ref(undefined) }),
}))

function verifyJob(status: string, over: Partial<NonNullable<BackgroundJobSummaryFragment['verifyProgress']>> = {}) {
  return {
    __typename: 'BackgroundJobGql',
    id: 'job-1',
    jobType: 'ChunkStoreVerify',
    status,
    chunkStoreId: 'store-1',
    createdAt: '2026-12-11T00:00:00Z',
    startedAt: null,
    completedAt: null,
    errorDetails: null,
    rebuildProgress: null,
    upgradeProgress: null,
    gcProgress: null,
    verifyProgress: {
      __typename: 'VerifyJobProgressGql',
      phase: 'Completed',
      totalBuckets: 8192,
      processedBuckets: 8192,
      bucketsWithFindings: 1,
      entriesVerified: 10,
      bytesVerified: 1000,
      findings: 1,
      badObjects: 0,
      totalReleases: 3,
      checkedReleases: 3,
      affectedReleases: 0,
      missingChunks: 0,
      catalogueRowsRemoved: 0,
      ...over,
    },
  } as unknown as BackgroundJobSummaryFragment
}

describe('JobProgress (verify)', () => {
  it('shows the removed catalogue rows and what to do about them', () => {
    const wrapper = mount(JobProgress, {
      props: { job: verifyJob('Failed', { badObjects: 1, affectedReleases: 2, catalogueRowsRemoved: 1 }) },
    })

    const figures = wrapper.get('[data-testid="verify-figures"]').text()
    expect(figures).toContain('Catalogue rows removed')
    expect(figures).toContain('2 / 3')
    expect(wrapper.text()).toContain('Republish the affected releases')
    const findings = wrapper.get('[data-testid="bucket-findings"]')
    expect(findings.text()).toBe('1 with findings')
    expect(findings.classes()).toContain('text-destructive')
  })

  it('reports a completed verify with only warnings as a warning, not a failure', () => {
    const wrapper = mount(JobProgress, { props: { job: verifyJob('Completed') } })

    const findings = wrapper.get('[data-testid="bucket-findings"]')
    expect(findings.text()).toBe('1 with findings')
    expect(findings.classes()).toContain('text-warning')
    expect(findings.classes()).not.toContain('text-destructive')
    expect(wrapper.text()).not.toContain('Republish')
  })
})
