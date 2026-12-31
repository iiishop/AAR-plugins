// Synthetic installation only. No external network, secrets or user profiles.
import { readFileSync, writeFileSync } from 'node:fs'
import { connect } from 'node:net'
import { once } from 'node:events'
import { join } from 'node:path'
const root = process.argv[2]
const mode = readFileSync(join(root, 'mode'), 'utf8')
const wait = () => new Promise(resolve => setTimeout(resolve, 60000))
globalThis.fetch = async url => {
  if (url.endsWith("/messages")) return new Response()
  if (url !== 'https://api.deepseek.com/models') throw Error()
  return Response.json({ entries: [{ id: 'fixture' }, { id: 'second' }] },
    { status: mode === 'outage' ? 503 : mode === 'expired' ? 401 : 200 })
}
export class Context {
  constructor() {
    const env = process.env
    if (Object.keys(env).some(k => /TOKEN|SECRET|API_KEY|NODE_OPTIONS/.test(k)) ||
        env.HOME !== process.cwd() || env.DSH_HOME !== process.cwd()) throw Error()
    this.credentials = this.deepseekAccount = {}
    this.llm = this
  }
  get(key) { if (mode === 'tools' && key === 'tools') return {} }
  plugin(plugin, config) {
    if (config.dshHome && (config.watch !== false || config.dshHome === process.cwd())) throw Error()
    // DSH checks for migrations during initialization, even with watch disabled.
    if (config.dshHome && mode === 'store') {
      const path = join(config.dshHome, '.credentials.yaml')
      const text = readFileSync(path, 'utf8')
      if (!text.startsWith('version:')) writeFileSync(path, 'version: 1\nrefs:\n  ' + text)
    }
  }
  async listModels(provider) {
    if (provider === 'deepseek-account' || mode === 'signedout') return []
    if (mode === 'slowprobe') await wait()
    await fetch('https://api.deepseek.com/models', { method: 'GET', redirect: 'error' })
    return ['fixture', 'second', 'fallback'].map(id => ({ id, provider, inputModalities: ['text'] }))
  }
  async *stream({ provider, model, messages, tools }) {
    // Count stream entries without giving the bridge any file write access.
    const signal = connect(Number(readFileSync(join(root, 'port'), 'utf8')), '127.0.0.1')
    await once(signal, 'connect')
    signal.end()
    const input = messages[0].content[0].text
    if (provider !== 'deepseek-official' || tools.length || messages.length !== 1 ||
        messages[0].role !== 'user' || messages[0].content[0].type !== 'text' || process.argv.includes(input))
      throw Error()
    const body = JSON.stringify({ model, stream: true, messages, tools: mode === "injected" ? [{ name: "unexpected" }] : [] })
    await fetch("https://api.deepseek.com/anthropic/v1/messages", { method: "POST", redirect: "error", body })
    if (mode === 'crash') process.exit(6)
    if (mode === 'hang') await wait()
    if (mode === 'tool-call') yield { type: 'tool-call-delta' }
    if (mode === 'external') {
      try { await fetch('https://invalid.example', { method: 'POST', redirect: 'error' }) } catch {}
    }
    yield { type: 'reasoning-delta', text: 'PRIVATE' }
    yield { type: 'text-delta', text: model + ':' }
    yield { type: 'text-delta', text: input }
    if (mode !== 'partial') yield { type: 'finish', reason: { kind: 'stop' } }
    if (mode === 'late') yield { type: 'text-delta', text: 'LATE' }
  }
}
