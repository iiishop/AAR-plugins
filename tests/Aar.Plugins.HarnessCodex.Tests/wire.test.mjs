// Optional Linux protocol check. The production plugin never starts a turn.
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { createInterface } from 'node:readline'
import { fileURLToPath } from 'node:url'
import { setTimeout as delay } from 'node:timers/promises'
import test from 'node:test'

test('0.177.3 exposes message_user with empty environments and dynamicTools', () => run('empty'))
test('thread/start launches configured MCP despite mcp_servers={} and exposes resources', () => run('thread'))
test('account and model discovery leaves configured MCP stopped', () => run('probe'))

async function run(mode) {
  const cwd = mkdtempSync(join(tmpdir(), 'aar-wire-'))
  const marker = join(cwd, 'mcp-started')
  if (mode !== 'empty') {
    const fixture = fileURLToPath(new URL('./mcp-fixture.mjs', import.meta.url))
    writeFileSync(join(cwd, 'config.toml'), [
      '[mcp_servers.fixture]',
      'command = ' + JSON.stringify(process.execPath),
      'args = ' + JSON.stringify([fixture, marker])
    ].join('\n'))
  }
  let tools, requests = 0, probed = false
  const server = createServer(async (req, res) => {
    if (req.method !== 'POST') return res.writeHead(404).end()
    requests++
    let body = ''
    for await (const part of req) body += part
    tools = JSON.parse(body).tools
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const emit = (type, fields) => res.write('data: ' + JSON.stringify({ type, ...fields }) + '\n\n')
    const response = { id: 'demo', status: 'in_progress', output: [] }
    const item = { type: 'message', id: 'msg', role: 'assistant', content: [] }
    emit('response.created', { response })
    emit('response.output_item.added', { item, output_index: 0 })
    emit('response.output_text.delta', { item_id: item.id, delta: 'synthetic', output_index: 0, content_index: 0 })
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  const endpoint = 'http://127.0.0.1:' + server.address().port + '/v1'
  const disabled = ['hooks', 'shell_tool', 'plugins', 'remote_plugin', 'mcp_connection_sharing',
    'shell_snapshot']
  if (mode !== 'probe') disabled.push('view_image', 'goals', 'multi_agent', 'multi_agent_v2', 'image_generation')
  const args = ['app-server', '--stdio', ...disabled.flatMap(k => ['--disable', k]),
    '-c', 'mcp_servers={}']
  if (mode !== 'probe') args.push('-c', 'web_search="disabled"', '-c', 'model_provider="demo"',
    '-c', 'model_providers.demo={name="demo",base_url="' + endpoint + '",wire_api="responses",requires_openai_auth=false}'
  )
  const child = spawn('codex', args, { cwd, env: { HOME: cwd, CODEX_HOME: cwd, PATH: process.env.PATH }, stdio: ['pipe', 'pipe', 'ignore'] })
  const closed = once(child, 'close')
  const send = (method, params, id) => child.stdin.write(JSON.stringify({ id, method, params }) + '\n')
  const timer = setTimeout(() => child.kill(), 8000)
  try {
    send('initialize', { clientInfo: { name: 'aar_codex', version: '1.0.0' }, capabilities: mode === 'probe' ? undefined : { experimentalApi: true } }, 1)
    let threadId, turnId, interrupted = false, delta = false
    for await (const line of createInterface({ input: child.stdout })) {
      const { id, result, error, method, params } = JSON.parse(line)
      assert.ok(!error)
      if (id === 1) {
        assert.ok(result.userAgent.startsWith('aar_codex/0.177.3 '))
        send('initialized')
        if (mode === 'probe') {
          send('account/read', { refreshToken: false }, 2)
          continue
        }
        assert.equal(existsSync(marker), false)
        send('thread/start', { ephemeral: true, environments: [], dynamicTools: [], sandbox: 'read-only',
          approvalPolicy: 'never', model: 'gpt-5.4', modelProvider: 'demo' }, 2)
      }
      if (id === 2) {
        if (mode === 'probe') {
          assert.ok('account' in result)
          send('model/list', { cursor: null, includeHidden: false }, 3)
          continue
        }
        assert.equal(result.modelProvider, 'demo')
        assert.equal(result.sandbox.type, 'readOnly')
        threadId = result.thread.id
        if (mode === 'thread') {
          // Observe process launch before issuing turn/start.
          for (let i = 0; i < 100 && !existsSync(marker); i++) await delay(20)
          assert.ok(existsSync(marker), 'thread/start did not launch MCP')
        }
        send('turn/start', { threadId, environments: [], input: [{ type: 'text', text: 'synthetic' }] }, 3)
      }
      if (id === 3 && mode === 'probe') {
        assert.ok(Array.isArray(result.data))
        probed = true
        break
      }
      if (id === 3) turnId = result.turn.id
      if (method === 'item/agentMessage/delta') {
        assert.equal(params.turnId, turnId)
        assert.equal(params.threadId, threadId)
        assert.equal(params.delta, 'synthetic')
        delta = true
        send('turn/interrupt', { threadId, turnId }, 4)
      }
      if (method === 'turn/completed') {
        assert.equal(params.turn.id, turnId)
        interrupted = params.turn.status === 'interrupted'
        break
      }
    }
    if (mode === 'probe') {
      assert.ok(probed)
      assert.equal(requests, 0)
      return
    }
    assert.equal(requests, 1)
    if (mode === 'thread') {
      for (const name of ['list_mcp_resources', 'list_mcp_resource_templates', 'read_mcp_resource'])
        assert.ok(tools.some(tool => tool.name === name), name)
    }
    assert.ok(delta && interrupted)
    assert.ok(tools.some(tool => tool.name === 'message_user'))
  } finally {
    child.stdin.end()
    server.closeAllConnections()
    server.close()
    await closed
    clearTimeout(timer)
    const launched = existsSync(marker)
    rmSync(cwd, { recursive: true, force: true })
    if (mode === 'probe') assert.equal(launched, false)
  }
}
