import { test } from 'node:test'
import assert from 'node:assert/strict'
import { setImmediate as settle } from 'node:timers/promises'
import { JSDOM } from 'jsdom'
import { mount } from '../../plugins/harness-daemon/ui/main.mjs'

function provider(providerKey) {
  return { providerKey, name: 'same name', userContext: 'synthetic', installState: 'installed',
    authState: 'not_required', toolPolicyState: 'enforced', availability: 'available', status: 'ok' }
}
const run = { runId: 'r', providerKey: 'a', status: 'running', terminal: false }
const delta = { runId: 'r', seq: 1, type: 'delta', text: '<input>' }

async function panel(t, handlers) {
  const { window } = new JSDOM()
  globalThis.document = window.document
  const calls = []
  const port = direction => async ({ targetPort, operation, payload }) => {
    const write = ['providers.probe', 'runs.start', 'runs.cancel'].includes(operation)
    assert.equal(direction, write ? 'write' : 'read')
    assert.equal(targetPort, 'aar.harness.daemon/main/' + direction)
    calls.push({ operation, payload })
    if (handlers[operation]) return handlers[operation](payload)
    if (operation === 'providers.list') return { providers: [provider('a'), provider('b')] }
    if (operation === 'runs.list') return { runs: [] }
    throw Error(operation)
  }
  const dispose = mount(document.body, { context: { pluginId: 'aar.harness.daemon' },
    ports: { command: port('write'), query: port('read') } })
  t.after(() => { dispose(); window.close(); delete globalThis.document })
  await settle()
  return { calls, $: selector => window.document.querySelector(selector) }
}

test('double click, same names, incremental cursor, cancel snapshot and late poll', async t => {
  const late = Promise.withResolvers()
  const { calls, $ } = await panel(t, {
    'runs.start': () => run,
    'runs.poll': ({ afterSeq }) => afterSeq ? late.promise : { ...run, lastSeq: 1, frames: [delta] },
    'runs.cancel': () => ({ ...run, status: 'cancelled', terminal: true, lastSeq: 2, frames: [delta] }),
  })
  $('#start').click()
  $('#start').click()
  await settle()
  assert.deepEqual(calls.filter(c => c.operation === 'runs.start').map(c => c.payload.providerKey), ['a'])
  assert.deepEqual(calls.filter(c => c.operation === 'runs.poll').map(c => c.payload.afterSeq), [0, 1])
  $('nav button:last-child').click()
  assert.equal($('#target').textContent, 'b')
  assert.equal($('pre').textContent, '暂无输出')
  $('nav button').click()
  $('#cancel').click()
  await settle()
  late.resolve({ ...run, lastSeq: 2, frames: [{ ...delta, seq: 2, text: 'late' }] })
  await settle()
  assert.equal($('#state').textContent, '已取消')
  assert.equal($('pre').textContent, '<input>')
  assert.equal($('pre input'), null)
})

test('unknown receipt blocks resubmission until refresh resumes without replay', async t => {
  let active
  const { calls, $ } = await panel(t, {
    'runs.start': ({ requestId }) => { active = { ...run, requestId, terminal: true }; throw Error('offline') },
    'runs.list': () => ({ runs: active ? [{ ...run, runId: 'unrelated' }, active] : [] }),
    'runs.poll': () => ({ ...run, lastSeq: 1, terminal: true, status: 'completed', frames: [delta] }),
  })
  $('#start').click()
  await settle()
  assert.equal($('#start').disabled, true)
  $('#refresh').click()
  await settle()
  assert.equal($('#state').textContent, '已完成')
  assert.equal(calls.filter(c => c.operation === 'runs.start').length, 1)
  assert.equal(calls.find(c => c.operation === 'runs.poll').payload.runId, 'r')
})

test('disconnect invalidates selection and stale probe, never silently retargets', async t => {
  const probe = Promise.withResolvers()
  let keys = ['a','b']
  const { $ } = await panel(t, {
    'providers.list': () => ({ providers: keys.map(provider) }),
    'providers.probe': () => probe.promise,
  })
  $('#probe').click()
  keys = ['b']
  $('#refresh').click()
  await settle()
  $('#refresh').click()
  await settle()
  assert.equal($('#work').hidden, true)
  $('nav button').click()
  probe.resolve({ ...provider('a'), availability: 'restricted' })
  await settle()
  assert.equal($('#target').textContent, 'b')
  assert.equal($('#start').disabled, false)
})

test('an older empty snapshot cannot clear a later missing receipt', async t => {
  const ack = Promise.withResolvers(), delayed = Promise.withResolvers()
  let request, accepted
  const { calls, $ } = await panel(t, {
    'providers.list': async () => {
      if (request) await delayed.promise
      return { providers: [provider('a')] }
    },
    'runs.start': payload => { request = payload; return ack.promise },
    'runs.list': () => ({ runs: accepted ? [{ ...run, runId: 'other' }, accepted] : [] }),
    'runs.poll': () => new Promise(() => {}),
  })
  $('#start').click()
  $('#refresh').click()
  await settle()
  assert.equal(calls.filter(c => c.operation === 'runs.list').length, 2)
  accepted = { ...run, requestId: request.requestId }
  ack.reject(Error('port_unavailable'))
  await settle()
  delayed.resolve()
  await settle()
  assert.equal($('#start').disabled, true, $('#detail').textContent)
  $('#start').click()
  $('#refresh').click()
  await settle()
  assert.equal($('#cancel').hidden, false)
  assert.equal(calls.find(c => c.operation === 'runs.poll').payload.runId, 'r')
  assert.equal(calls.filter(c => c.operation === 'runs.start').length, 1)
})
