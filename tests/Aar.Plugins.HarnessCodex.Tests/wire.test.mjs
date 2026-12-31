// Optional Linux protocol check. Uses only temporary synthetic homes and a loopback Responses server.
import assert from 'node:assert/strict'
import { spawn } from 'node:child_process'
import { once } from 'node:events'
import { existsSync, readFileSync, mkdirSync, symlinkSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { createServer } from 'node:http'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { createInterface } from 'node:readline'
import { fileURLToPath } from 'node:url'
import { setTimeout as delay } from 'node:timers/promises'
import { zstdDecompressSync } from 'node:zlib'
import test from 'node:test'

test('0.177.3 exposes message_user with empty environments and dynamicTools', () => run('empty'))
test('thread/start launches configured MCP despite mcp_servers={} and exposes resources', () => run('thread'))
test('account and model discovery leaves configured MCP stopped', () => run('probe'))

test('CODEX_HOME alone leaves user skills visible', () => run('home'))

test('CLI ends a truncated stream without retrying the POST', () => run('truncated'))
test('CLI does not replay a failed HTTP request', () => run('unavailable'))

test('isolated CLI rejects message_user locally, interrupts and starts fresh', async () => {
  const first = await run('ask')
  const second = await run('fresh')
  assert.notEqual(first, second)
})

async function run(mode) {
  const broken = mode === 'truncated' || mode === 'unavailable'
  const isolated = broken || mode === 'home' || mode === 'ask' || mode === 'fresh'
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
  let home = cwd, codex = cwd, work = cwd
  if (isolated) {
    const folder = (...parts) => {
      const path = join(cwd, ...parts)
      mkdirSync(path, { recursive: true })
      return path
    }
    home = folder('private', 'home')
    codex = folder('private', 'codex')
    work = folder('private', 'work')
    const user = folder('user')
    if (mode === 'home') home = user
    // Seed both project ancestors and user discovery roots.
    const source = folder('user', '.codex')
    writeFileSync(join(source, 'config.toml'), readFileSync(join(cwd, 'config.toml')))
    writeFileSync(join(source, 'auth.json'), '{}')
    symlinkSync(join(source, 'auth.json'), join(codex, 'auth.json'))
    writeFileSync(join(cwd, 'AGENTS.md'), 'PRIVATE_PARENT_INSTRUCTIONS')
    for (const root of [source, join(user, '.agents'), join(cwd, '.agents')]) {
      const skill = join(root, 'skills', 'private-test')
      mkdirSync(skill, { recursive: true })
      writeFileSync(join(skill, 'SKILL.md'), '---\nname: private-test\ndescription: PRIVATE_SKILL\n---\nPRIVATE_SKILL')
    }
  }
  let tools, requests = 0, probed = false, rejected = false
  const bodies = []
  const server = createServer(async (req, res) => {
    if (req.method !== 'POST') return res.writeHead(404).end()
    requests++
    const parts = []
    for await (const part of req) parts.push(part)
    const bytes = Buffer.concat(parts)
    const body = (req.headers['content-encoding'] === 'zstd' ? zstdDecompressSync(bytes) : bytes).toString()
    bodies.push(body)
    const data = JSON.parse(body)
    tools = data.tools
    if (mode === 'ask' && requests === 2) {
      rejected = data.input.some(x => x.type === 'function_call_output' && x.call_id === 'call_test' &&
        x.output === 'request_user_input is unavailable in Default mode')
    }
    if (mode === 'unavailable') return res.writeHead(503).end()
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const emit = (type, fields) => res.write('data: ' + JSON.stringify({ type, ...fields }) + '\n\n')
    const response = { id: 'demo', status: 'in_progress', output: [] }
    const item = { type: 'message', id: 'msg', role: 'assistant', content: [] }
    emit('response.created', { response })
    if (mode === 'ask' && requests === 1) {
      const fn = { type: 'function_call', id: 'fc_test', name: 'request_user_input',
        namespace: 'message_user', call_id: 'call_test',
        arguments: JSON.stringify({ questions: [{ id: 'choice', header: 'Test', question: 'Choose?',
          options: [{ label: 'A', description: 'First' }, { label: 'B', description: 'Second' }] }] }) }
      emit('response.output_item.added', { item: fn, output_index: 0 })
      emit('response.output_item.done', { item: fn, output_index: 0 })
      emit('response.completed', { response: { ...response, status: 'completed', output: [fn] } })
      return res.end()
    }
    emit('response.output_item.added', { item, output_index: 0 })
    for (const delta of ['syn', 'thetic']) {
      emit('response.output_text.delta', { item_id: item.id, delta, output_index: 0, content_index: 0 })
      await delay(100)
    }
    if (mode === 'truncated') return res.end()
    if (mode === 'fresh') {
      item.content = [{ type: 'output_text', text: 'synthetic' }]
      emit('response.output_item.done', { item, output_index: 0 })
      emit('response.completed', { response: { ...response, status: 'completed', output: [item] } })
      res.end()
    }
  })
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  const endpoint = 'http://127.0.0.1:' + server.address().port + '/v1'
  const disabled = ['hooks', 'shell_tool', 'plugins', 'remote_plugin', 'mcp_connection_sharing',
    'shell_snapshot']
  if (mode !== 'probe') disabled.push('view_image', 'goals', 'multi_agent', 'multi_agent_v2', 'image_generation')
  const args = ['app-server', '--stdio', ...disabled.flatMap(k => ['--disable', k]),
    '-c', 'mcp_servers={}']
  if (mode !== 'probe') args.push('-c', 'web_search="disabled"',
    '-c', 'model_providers.aar_codex={name="OpenAI",wire_api="responses",requires_openai_auth=true,' +
      'supports_websockets=false,request_max_retries=0,stream_max_retries=0,base_url="' + endpoint + '"}'
  )
  if (isolated) args.push('--enable', 'skip_host_skill_discovery', '--disable', 'unified_exec',
    '--disable', 'apps', '--disable', 'enable_mcp_apps', '--disable', 'skill_mcp_dependency_install',
    '--disable', 'sleep_tool', '--disable', 'tool_search', '-c', 'project_root_markers=[]',
    '-c', 'cli_auth_credentials_store="file"')
  const child = spawn('codex', args, { cwd: work, env: { HOME: home, CODEX_HOME: codex, PATH: process.env.PATH }, stdio: ['pipe', 'pipe', 'ignore'] })
  const closed = once(child, 'close')
  const send = (method, params, id) => child.stdin.write(JSON.stringify({ id, method, params }) + '\n')
  const timer = setTimeout(() => child.kill(), 8000)
  try {
    send('initialize', { clientInfo: { name: 'aar_codex', version: '1.0.0' }, capabilities: mode === 'probe' ? undefined : { experimentalApi: true } }, 1)
    let threadId, turnId, terminal
    const chunks = []
    for await (const line of createInterface({ input: child.stdout })) {
      const { id, result, error, method, params } = JSON.parse(line)
      assert.ok(!error)
      assert.ok(!(method && id !== undefined), 'unexpected server request')
      if (id === 1) {
        assert.ok(result.userAgent.startsWith('aar_codex/0.177.3 '))
        send('initialized')
        if (mode === 'probe') {
          send('account/read', { refreshToken: false }, 2)
          continue
        }
        assert.equal(existsSync(marker), false)
        send('thread/start', { ephemeral: true, environments: [], dynamicTools: [], sandbox: 'read-only',
          approvalPolicy: 'never', model: 'gpt-5.4', modelProvider: 'aar_codex' }, 2)
      }
      if (id === 2) {
        if (mode === 'probe') {
          assert.ok('account' in result)
          send('model/list', { cursor: null, includeHidden: false }, 3)
          continue
        }
        assert.equal(result.modelProvider, 'aar_codex')
        assert.equal(result.sandbox.type, 'readOnly')
        threadId = result.thread.id
        if (isolated) {
          send('mcpServerStatus/list', { threadId, limit: 1 }, 5)
          continue
        }
      }
      if (id === 5 || (id === 2 && !isolated)) {
        if (id === 5) {
          assert.deepEqual(result.data, [])
          assert.equal(result.nextCursor, null)
          assert.equal(existsSync(marker), false)
        }
        if (mode === 'thread') {
          // Observe process launch before issuing turn/start.
          for (let i = 0; i < 100 && !existsSync(marker); i++) await delay(20)
          assert.ok(existsSync(marker), 'thread/start did not launch MCP')
        }
        send('turn/start', { threadId, environments: [], input: [{ type: 'text', text: mode === 'ask' ? 'FIRST_ONLY' : 'synthetic' }] }, 3)
      }
      if (id === 3 && mode === 'probe') {
        assert.ok(Array.isArray(result.data))
        probed = true
        break
      }
      if (id === 3) turnId = result.turn.id
      if (method === 'error') assert.equal(params.willRetry, false)
      if (method === 'item/agentMessage/delta') {
        assert.equal(params.turnId, turnId)
        assert.equal(params.threadId, threadId)
        chunks.push(params.delta)
        if (chunks.length === 2 && mode !== 'fresh' && !broken) send('turn/interrupt', { threadId, turnId }, 4)
      }
      if (method === 'turn/completed') {
        assert.equal(params.turn.id, turnId)
        terminal = params.turn.status
        break
      }
    }
    if (mode === 'probe') {
      assert.ok(probed)
      assert.equal(requests, 0)
      return
    }
    assert.equal(requests, mode === 'ask' ? 2 : 1)
    if (mode === 'ask') assert.ok(rejected)
    if (isolated) {
      for (const body of bodies) {
        if (mode === 'home') assert.ok(body.includes('private-test'))
        else assert.ok(!body.includes('PRIVATE_') && !body.includes('private-test'), 'user skill or instructions leaked')
        if (mode === 'fresh') assert.ok(!body.includes('FIRST_ONLY'))
        const tools = JSON.parse(body).tools
        assert.deepEqual(tools.map(t => t.name), ['message_user'])
        assert.deepEqual(tools[0].tools.map(t => t.name), ['request_user_input'])
      }
    }
    if (mode === 'thread') {
      for (const name of ['list_mcp_resources', 'list_mcp_resource_templates', 'read_mcp_resource'])
        assert.ok(tools.some(tool => tool.name === name), name)
    }
    assert.deepEqual(chunks, mode === 'unavailable' ? [] : ['syn', 'thetic'])
    assert.equal(terminal, broken ? 'failed' : mode === 'fresh' ? 'completed' : 'interrupted')
    assert.ok(tools.some(tool => tool.name === 'message_user'))
    return threadId
  } finally {
    child.stdin.end()
    server.closeAllConnections()
    server.close()
    await closed
    clearTimeout(timer)
    const launched = existsSync(marker)
    rmSync(cwd, { recursive: true, force: true })
    if (mode === 'probe' || isolated) assert.equal(launched, false)
  }
}
