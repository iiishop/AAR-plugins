// Optional Linux protocol check. The production plugin never starts a turn.
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { mkdtempSync, rmSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { createInterface } from 'node:readline'
import test from 'node:test'

test('0.177.3 still exposes tools with empty environments and dynamicTools', async () => {
  const cwd = mkdtempSync(join(tmpdir(), 'aar-wire-'))
  let tools, requests = 0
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
    'shell_snapshot', 'view_image', 'goals', 'multi_agent', 'multi_agent_v2', 'image_generation']
  const child = spawn('codex', ['app-server', '--stdio', ...disabled.flatMap(k => ['--disable', k]),
    '-c', 'mcp_servers={}', '-c', 'web_search="disabled"', '-c', 'model_provider="demo"',
    '-c', 'model_providers.demo={name="demo",base_url="' + endpoint + '",wire_api="responses",requires_openai_auth=false}'
  ], { cwd, env: { HOME: cwd, CODEX_HOME: cwd, PATH: process.env.PATH }, stdio: ['pipe', 'pipe', 'ignore'] })
  const closed = once(child, 'close')
  const send = (method, params, id) => child.stdin.write(JSON.stringify({ id, method, params }) + '\n')
  const timer = setTimeout(() => child.kill(), 8000)
  try {
    send('initialize', { clientInfo: { name: 'aar_codex', version: '1.0.0' }, capabilities: { experimentalApi: true } }, 1)
    let threadId, turnId, interrupted = false, delta = false
    for await (const line of createInterface({ input: child.stdout })) {
      const { id, result, error, method, params } = JSON.parse(line)
      assert.ok(!error)
      if (id === 1) {
        assert.ok(result.userAgent.startsWith('aar_codex/0.177.3 '))
        send('initialized')
        send('thread/start', { ephemeral: true, environments: [], dynamicTools: [], sandbox: 'read-only',
          approvalPolicy: 'never', model: 'gpt-5.4', modelProvider: 'demo' }, 2)
      }
      if (id === 2) {
        assert.equal(result.modelProvider, 'demo')
        assert.equal(result.sandbox.type, 'readOnly')
        threadId = result.thread.id
        send('turn/start', { threadId, environments: [], input: [{ type: 'text', text: 'synthetic' }] }, 3)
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
    assert.equal(requests, 1)
    assert.ok(delta && interrupted)
    assert.ok(tools.some(tool => tool.name === 'message_user'))
  } finally {
    child.stdin.end()
    server.closeAllConnections()
    server.close()
    await closed
    clearTimeout(timer)
    rmSync(cwd, { recursive: true, force: true })
  }
})
