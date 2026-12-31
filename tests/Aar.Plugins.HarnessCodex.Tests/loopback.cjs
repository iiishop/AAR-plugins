// Test-only stdio relay. The published plugin sets the transport policy.
// Replace only the account/model replies and the destination of the synthetic turn.
const { spawn } = require('node:child_process')
const { createServer } = require('node:http')
const { createInterface } = require('node:readline')
const { readFileSync, appendFileSync, existsSync } = require('node:fs')
const { join, isAbsolute, dirname } = require('node:path')

module.exports = root => {
  const cli = readFileSync(join(root, 'cli'), 'utf8')
  if (!isAbsolute(cli)) process.exit(2)
  const posts = join(root, 'posts')
  const server = createServer(async (req, res) => {
    if (req.method !== 'POST') return res.writeHead(404).end()
    const buffers = []
    for await (const chunk of req) buffers.push(chunk)
    const bytes = Buffer.concat(buffers)
    const body = (req.headers['content-encoding'] === 'zstd' ? require('node:zlib').zstdDecompressSync(bytes) : bytes).toString()
    const truncate = !existsSync(posts)
    const input = body.includes('first-input') ? 'first' : body.includes('new-input') ? 'new' : 'other'
    appendFileSync(posts, input + '\n')
    const fault = join(root, 'http-error')
    if (truncate && existsSync(fault))
      return res.writeHead(Number(readFileSync(fault, 'utf8'))).end('PRIVATE unauthorized')
    res.writeHead(200, { 'Content-Type': 'text/event-stream' })
    const emit = (type, data) => res.write('data: ' + JSON.stringify({type,...data}) + '\n\n')
    const response = { id:'response', status:'in_progress', output:[] }
    const item = { type:'message', id:'msg', role:'assistant', content:[] }
    emit('response.created', {response})
    emit('response.output_item.added', {item, output_index:0})
    for (const delta of ['one','two']) {
      emit('response.output_text.delta', {item_id:item.id, delta, output_index:0, content_index:0})
      await new Promise(resolve => setTimeout(resolve, 100))
    }
    if (!truncate) {
      item.content = [{type:'output_text',text:'onetwo'}]
      emit('response.output_item.done', {item,output_index:0})
      emit('response.completed', {response:{...response,status:'completed',output:[item]}})
    }
    res.end()
  })
  server.listen(0, '127.0.0.1', () => {
    const endpoint = '"http://127.0.0.1:' + server.address().port + '/v1"'
    const args = process.argv.slice(2)
    args.push('-c', 'model_providers.aar_codex.base_url=' + endpoint)
    const child = spawn(cli, args, {stdio:['pipe','pipe','ignore']})
    child.stdout.pipe(process.stdout)
    child.once('exit', () => process.exit())
    createInterface({input:process.stdin}).on('line', line => {
      const {id,method,params} = JSON.parse(line)
      const reply = result => console.log(JSON.stringify({id,result}))
      if (method === 'account/read') return reply({account:{type:'chatgpt'}})
      if (method === 'model/list') return reply({data:[{id:'gpt-5.4',hidden:false}],nextCursor:null})
      if (method === 'thread/start') {
        if (params.modelProvider !== 'aar_codex') process.exit(3)
        appendFileSync(join(root, 'sessions'), dirname(process.env.HOME)+'\n')
      }
      child.stdin.write(line+'\n')
    })
  })
}
