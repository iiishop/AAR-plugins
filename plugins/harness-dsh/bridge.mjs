// One process, one DSH context. No profile loader, agent loop, tools, persistence or telemetry.
import { readFileSync, writeSync } from 'node:fs'
import { join } from 'node:path'
import { pathToFileURL } from 'node:url'
import { createInterface } from 'node:readline'
import { isDeepStrictEqual } from 'node:util'

const [root, credentialHome, mode] = process.argv.slice(2)
const version = '0.2.1-rc.5'
const send = frame => writeSync(1, JSON.stringify({ v: 1, ...frame }) + '\n')
function stop(code) {
  send({ type: 'error', code })
  process.exit(0)
}
function verify(dir, name, expected) {
  const pkg = JSON.parse(readFileSync(join(dir, 'package.json'), 'utf8'))
  if (pkg.name !== '@deepseek-ai/' + name || pkg.version !== expected) stop('incompatible_version')
}
async function load(name) {
  const dir = join(root, 'node_modules', '@deepseek-ai', name)
  verify(dir, name, name === 'cordis' ? '4.0.5' : version)
  return import(pathToFileURL(join(dir, 'lib', 'index.js')))
}

// DSH can fall back to a built-in catalog on listing failure. Require a fresh,
// authenticated response for this route. Never inspect or log request headers.
let transport
let listing, permitted, denied = false
async function guardedFetch(url, options) {
  if (!denied && options?.redirect === 'error') {
    if (listing && url === 'https://api.deepseek.com/models' && options.method === 'GET') {
      listing.attempted = true
      const response = await transport(url, options)
      listing.status = response.status
      if (response.ok) listing.ids = new Set(listing.parse(await response.clone().json()).entries.map(x => x.id))
      return response
    }
    if (permitted && url === 'https://api.deepseek.com/anthropic/v1/messages' && options.method === 'POST') {
      const expected = permitted
      permitted = undefined
      // Check the actual wire payload as well as the input to the adapter.
      denied = true
      const body = JSON.parse(options.body)
      const fields = ['model', 'messages', 'stream', 'max_tokens', 'thinking', 'output_config', 'tools']
      if (body.model !== expected.model || body.stream !== true ||
          !isDeepStrictEqual(body.messages, expected.messages) || !isDeepStrictEqual(body.tools, []) ||
          Object.keys(body).some(key => !fields.includes(key))) throw new Error('disallowed request')
      denied = false
      return transport(url, options)
    }
  }
  denied = true
  throw new Error('disallowed destination')
}

async function boot() {
  // Refuse standalone launches without enforced write denial. watch:false
  // disables reloads, but the credential service can still migrate on startup.
  if (!process.execArgv.includes('--permission') || !process.permission ||
      process.execArgv.some(arg => arg.startsWith('--allow-fs-write')) ||
      process.permission.has('fs.write', join(credentialHome, '.credentials.yaml'))) stop('unsupported_runtime')
  verify(root, 'dsh', version)
  const { Context } = await load('cordis')
  transport = globalThis.fetch
  globalThis.fetch = guardedFetch
  const ctx = new Context()
  for (const name of ['llm', 'credentials-local', 'authorization', 'deepseek-account-platform',
    'llm-deepseek-account', 'llm-deepseek-api-key']) {
    const plugin = await load('dsh-' + name)
    const config = name === 'credentials-local' ? { dshHome: credentialHome, watch: false } : {}
    try {
      await ctx.plugin(plugin.default ?? plugin, config)
    } catch (error) {
      if (name === 'credentials-local' && error.code === 'ERR_ACCESS_DENIED' &&
          error.permission === 'FileSystemWrite') stop('credential_store_read_only')
      throw error
    }
  }
  if (!ctx.llm || !ctx.credentials || !ctx.deepseekAccount || ctx.get('tools') || ctx.get('session') ||
      typeof ctx.llm.stream !== 'function') stop('unsupported_runtime')
  return { llm: ctx.llm, parse: (await load('dsh-llm-deepseek')).parseModelListing }
}

async function discover({ llm, parse }) {
  // Prefer a signed-in account. Never silently switch billing routes after a failure.
  for (const provider of ['deepseek-account', 'deepseek-official']) {
    listing = { parse }
    const offered = await llm.listModels(provider)
    if (denied) stop('unsupported_runtime')
    if (listing.status === 401 || listing.status === 403) stop('signed_out')
    if (!listing.attempted && !offered.length) continue
    if (!listing.ids) stop('listing_failed')
    const models = offered.filter(m => m.provider === provider && m.inputModalities.includes('text') &&
      listing.ids.has(m.id) && /^[a-zA-Z0-9][a-zA-Z0-9._-]{0,127}$/.test(m.id)).map(m => m.id)
    if (!models.length) stop('no_models')
    listing = undefined
    return { provider, models }
  }
  stop('signed_out')
}

async function run(llm, provider, models) {
  const lines = createInterface({ input: process.stdin })
  const line = await lines[Symbol.asyncIterator]().next()
  if (line.done) return
  const { model, input } = JSON.parse(line.value)
  if (!models.includes(model) || typeof input !== 'string' || input.length > 8192) stop('invalid_request')
  const messages = [{ role: 'user', content: [{ type: 'text', text: input }] }]
  permitted = { model, messages: structuredClone(messages) }
  let finished = false, visible = false
  for await (const event of llm.stream({ provider, model, messages, tools: [] })) {
    if (denied || event.type === 'tool-call-delta' || event.blockType === 'tool-call' ||
        event.reason?.kind === 'tool-calls') stop('unsupported_runtime')
    if (finished) stop('invalid_stream')
    if (event.type === 'text-delta' && event.text) {
      const frame = JSON.stringify({ v: 1, type: 'delta', text: event.text }) + '\n'
      // Flush each delta before the synchronous terminal write and process exit.
      await new Promise((resolve, reject) => process.stdout.write(frame, err => err ? reject(err) : resolve()))
      visible = true
    }
    if (event.type === 'finish') {
      if (event.reason.kind !== 'stop') stop(event.reason.kind === 'max-tokens' ? 'truncated' : 'inference_failed')
      finished = true
    }
  }
  if (!visible || !finished || denied || permitted) stop('invalid_stream')
  send({ type: 'completed' })
}

const runtime = await boot().catch(() => stop('bridge_missing'))
const { provider, models } = await discover(runtime).catch(() => stop('listing_failed'))
send({ type: 'ready', policy: 'text-only', models })
if (mode === 'run') await run(runtime.llm, provider, models).catch(() => stop(denied ? 'unsupported_runtime' : 'inference_failed'))
process.exit(0)
