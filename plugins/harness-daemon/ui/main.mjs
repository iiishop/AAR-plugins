const labels = new Map(Object.entries({
  installed: '已安装', missing: '未安装', authenticated: '已登录', signed_out: '未登录',
  not_required: '无需登录', enforced: '已限制', unsupported: '无法限制', unknown: '未知',
  available: '可用', unavailable: '不可用', restricted: '受限', starting: '启动中',
  running: '运行中', completed: '已完成', cancelled: '已取消', failed: '失败',
  timed_out: '已超时', rejected: '已拒绝', provider_disconnected: '提供方已断开',
  provider_unavailable: '提供方不可用，请刷新列表', worker_crashed: '子进程异常退出',
  probe_failed: '探测失败，请检查提供方', cannot_enforce_restriction: '无法限制工具，已阻止执行',
  timeout: '运行超过时限', user_cancelled: '已按要求停止', run_not_found: '记录已失效，未重发',
  capacity: '运行容量已满', environment_clean: '已检查子进程环境',
}))
const label = value => labels.get(value) ?? value ?? '未知'
const explain = data => [...new Set([data.errorCode, ...(data.diagnostics ?? [])].filter(Boolean))]
  .map(label).join(' · ')

export function mount(root, host) {
  root.innerHTML = `
    <header><h2>本机引擎 <small id="count"></small></h2><button id="refresh">刷新列表</button></header>
    <div role="status" id="notice"></div>
    <section id="empty" hidden>
      <h3>尚未连接引擎</h3>
      <p>Daemon 已就绪。在插件画布安装并授权启用提供方，重启宿主后检查连接。</p>
      <button id="inspect">查看连接</button>
    </section>
    <main hidden>
      <nav aria-label="选择提供方"></nav>
      <section id="work">
        <header><h2>验证接入</h2><button id="probe">探测能力</button></header>
        <div id="target"></div>
        <div id="models"></div>
        <div id="feedback" role="status"></div>
        <label id="fixture" hidden>合成场景
          <select>
            <option value="normal">正常流式输出</option><option value="slow">延迟响应（可取消）</option>
            <option value="late">终态后迟到</option><option value="crash">子进程崩溃</option>
            <option value="probe_fault">探测失败</option>
            <option value="cannot_enforce_restriction">工具无法限制</option>
          </select>
        </label>
        <label>测试输入<textarea rows="2" maxlength="8192" placeholder="输入一段测试文本，请勿填写凭据"></textarea></label>
        <header><span>单次运行 · 30 秒超时</span>
          <button id="start">开始运行</button><button id="cancel" hidden>取消运行</button>
        </header>
        <header class="result"><h3>运行输出</h3><strong id="state" role="status"></strong></header>
        <pre tabindex="0"></pre><div id="detail" role="status"></div>
      </section>
    </main>`
  const $ = selector => root.querySelector(selector)
  const input = $('textarea'), scenario = $('select')
  const items = new Map()
  let current, disconnected = false, disposed = false, refreshing = false
  const live = item => !disposed && items.get(item.key) === item
  function call(operation, payload = {}) {
    const write = ['providers.probe', 'runs.start', 'runs.cancel'].includes(operation)
    const targetPort = host.context.pluginId + '/main/' + (write ? 'write' : 'read')
    return host.ports[write ? 'command' : 'query']({ targetPort, operation, payload })
  }

  function render(item) {
    if (!live(item)) return
    const data = item.probe ?? item.base
    const { button, busy, stopping, run, pending } = item
    button.setAttribute('aria-pressed', String(item === current))
    button.querySelector('b').textContent = item.base.name || item.key
    button.querySelector('small').textContent = item.key
    const badge = button.querySelector('strong')
    badge.textContent = busy ? '运行中' : label(data.availability)
    badge.dataset.tone = busy ? 'running' : data.availability
    const values = [data.installState, data.authState, data.toolPolicyState]
    button.querySelectorAll('em').forEach((el, i) => { el.textContent = label(values[i]) })
    if (current !== item) return
    $('#target').textContent = item.key
    $('#models').textContent = '模型 · ' + (data.models?.join('、') || '暂无可用模型')
    $('#feedback').textContent = item.message || explain(data)
    $('#fixture').hidden = !item.synthetic
    $('#probe').disabled = scenario.disabled = busy || pending || refreshing
    $('#probe').textContent = pending ? '探测中…' : '探测能力'
    input.disabled = busy
    $('#start').hidden = busy
    $('#start').disabled = busy || refreshing || pending || item.uncertain || !input.value.trim() ||
      data.availability !== 'available' || data.status !== 'ok' ||
      data.installState !== 'installed' || !['authenticated','not_required'].includes(data.authState) ||
      data.toolPolicyState !== 'enforced'
    $('#cancel').hidden = !busy
    $('#cancel').disabled = stopping || !run
    $('#cancel').textContent = stopping ? '取消中…' : '取消运行'
    $('#state').textContent = item.state || '等待运行'
    $('#state').dataset.tone = item.tone || ''
    const output = $('pre')
    const follow = output.scrollHeight - output.scrollTop <= output.clientHeight + 8
    const text = item.text || (busy ? '等待响应…' : '暂无输出')
    if (output.textContent !== text) {
      output.textContent = text
      if (follow) output.scrollTop = output.scrollHeight
    }
    $('#detail').textContent = item.detail || ''
  }

  function select(item) {
    if (item && disconnected) {
      disconnected = false
      $('#notice').textContent = ''
    }
    const previous = current
    current = item
    if (previous) render(previous)
    $('#work').hidden = !item
    input.value = item?.draft ?? ''
    scenario.value = item?.scenario ?? 'normal'
    if (item) render(item)
    else {
      for (const selector of ['#target', '#models', '#feedback', '#state', 'pre', '#detail'])
        $(selector).textContent = ''
    }
  }

  function add(base) {
    const button = document.createElement('button')
    button.innerHTML = `<span><b></b><strong></strong></span><small></small>
      <span class="axes"><span>安装<em></em></span><span>认证<em></em></span><span>工具<em></em></span></span>`
    const synthetic = base.userContext === 'synthetic'
    const item = { key: base.providerKey, base, synthetic, button, draft: synthetic ? '你好，验证本机连接。' : '' }
    items.set(item.key, item)
    button.onclick = () => select(item)
    $('nav').append(button)
    render(item)
    return item
  }

  async function refresh() {
    if (refreshing || disposed) return
    refreshing = $('#refresh').disabled = true
    $('#notice').textContent = '正在读取连接…'
    items.forEach(render)
    try {
      // The list can predate a lost receipt or cancellation even if it arrives later.
      // Only reconcile providers idle when this refresh began.
      const inFlight = new Set([...items.values()].filter(item => item.busy || item.pending))
      const [{ providers }, { runs }] = await Promise.all([call('providers.list'), call('runs.list')])
      if (disposed) return
      const previous = current?.key
      const keys = new Set(providers.map(p => p.providerKey))
      for (const [key, item] of items) {
        if (!keys.has(key)) {
          item.button.remove()
          items.delete(key)
        }
      }
      for (const base of providers) {
        const item = items.get(base.providerKey) ?? add(base)
        item.base = base
        if (!inFlight.has(item) && !item.busy && !item.pending) {
          item.probe = item.message = undefined
          // A lost acknowledgement may already have a terminal result. Never replay the write.
          const match = runs.find(r => r.providerKey === item.key &&
            (item.uncertain ? r.requestId === item.requestId : !r.terminal))
          if (match) watch(item, match)
          else if (item.uncertain) item.detail = '未找到对应记录。再次运行会发送新请求。'
          item.uncertain = false
        }
      }
      if (previous && !items.has(previous)) disconnected = true
      $('#count').textContent = items.size + ' 个已连接'
      $('#empty').hidden = items.size > 0
      $('main').hidden = !items.size
      $('#notice').textContent = disconnected ? '所选提供方已断开。' + (items.size ? '请选择其他引擎。' : '') : ''
      if (disconnected || !current) select(disconnected ? undefined : items.values().next().value)
    } catch {
      if (current) disconnected = true
      items.clear()
      $('nav').replaceChildren()
      select(undefined)
      $('main').hidden = $('#empty').hidden = true
      $('#count').textContent = ''
      $('#notice').textContent = '无法读取连接，请检查宿主和授权后刷新列表。'
    } finally {
      refreshing = $('#refresh').disabled = false
      items.forEach(render)
    }
  }

  function params(item) {
    return { providerKey: item.key, ...(item.synthetic && { scenario: scenario.value }) }
  }
  $('#probe').onclick = async () => {
    const item = current
    item.pending = true
    item.message = ''
    render(item)
    try {
      const data = await call('providers.probe', params(item))
      item.probe = data
      item.message = explain(data) || '探测完成'
    } catch {
      item.probe = { availability: 'unknown' }
      item.message = '无法探测，请刷新列表'
    } finally {
      item.pending = false
      render(item)
    }
  }

  function apply(item, run, page) {
    if (!live(item) || item.run !== run || !item.busy) return
    if (page.status === 'rejected') {
      item.busy = false
      item.state = '已拒绝'
      item.detail = explain(page)
    } else {
      if (page.runId !== run.runId || page.providerKey !== item.key) throw Error()
      for (const frame of page.frames) {
        if (frame.runId !== run.runId || frame.seq <= item.cursor) continue
        if (frame.type === 'delta') item.text += frame.text ?? ''
        if (frame.type === 'status') item.detail = label(frame.text)
      }
      item.cursor = page.lastSeq
      item.busy = !page.terminal
      item.state = label(page.status)
      item.tone = page.status
      if (page.terminal) {
        item.detail = explain(page) || item.detail
        if (page.errorCode === 'provider_disconnected') {
          item.probe = { availability: 'unavailable' }
          item.message = '连接已断开，请刷新列表'
        }
      }
    }
    render(item)
  }

  async function watch(item, run) {
    Object.assign(item, { run, requestId: run.requestId, busy: true, stopping: false, cursor: 0, text: '', detail: '', state: label(run.status) })
    render(item)
    try {
      while (live(item) && item.run === run && item.busy) {
        const page = await call('runs.poll', { runId: run.runId, afterSeq: item.cursor, waitMs: 1200 })
        apply(item, run, page)
      }
    } catch {
      if (!live(item) || item.run !== run || !item.busy) return
      item.busy = false
      item.uncertain = true
      item.state = '连接中断'
      item.detail = '结果未知，请刷新列表核对在途运行。未自动重发。'
      render(item)
    }
  }

  $('#start').onclick = async () => {
    const item = current
    if (item.busy || $('#start').disabled) return
    Object.assign(item, { busy: true, run: null, stopping: false, text: '', detail: '', state: '启动中', tone: '' })
    render(item)
    item.requestId = crypto.randomUUID()
    try {
      const run = await call('runs.start', { ...params(item), input: input.value,
        sessionId: crypto.randomUUID(), requestId: item.requestId })
      if (!live(item)) return
      if (run.runId) return watch(item, run)
      item.state = label(run.status)
      item.detail = explain(run)
    } catch {
      item.uncertain = true
      item.state = '未收到回执'
      item.detail = '请刷新列表核对在途运行。未自动重发。'
    }
    item.busy = false
    render(item)
  }
  $('#cancel').onclick = async () => {
    const item = current, run = item.run
    if (!run || !item.busy || item.stopping) return
    item.stopping = true
    render(item)
    try {
      apply(item, run, await call('runs.cancel', { runId: run.runId }))
    } catch {
      if (item.run !== run || !item.busy) return
      item.stopping = false
      item.detail = '未确认取消，可重试'
      render(item)
    }
  }
  input.oninput = () => { current.draft = input.value; render(current) }
  scenario.onchange = () => {
    current.scenario = scenario.value
    current.probe = current.message = undefined
    render(current)
  }
  $('#refresh').onclick = refresh
  $('#inspect').onclick = () => host.navigation.inspectPlugin().catch(() => {
    $('#notice').textContent = '请从插件画布查看连接。'
  })
  refresh()
  return () => { disposed = true; items.clear() }
}
