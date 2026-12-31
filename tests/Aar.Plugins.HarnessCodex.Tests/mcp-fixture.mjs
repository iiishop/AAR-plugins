// An isolated stdio server. Mark process startup before receiving any RPCs.
import { writeFileSync } from 'node:fs'
import { createInterface } from 'node:readline'

writeFileSync(process.argv[2], 'started')
for await (const line of createInterface({ input: process.stdin })) {
  const { id, method, params } = JSON.parse(line)
  if (id === undefined) continue
  const result = {
    initialize: {
      protocolVersion: params?.protocolVersion,
      capabilities: { resources: {}, tools: {} },
      serverInfo: { name: 'fixture', version: '1.0.0' }
    },
    'tools/list': { tools: [] },
    'resources/list': { resources: [{ uri: 'fixture://demo', name: 'demo' }] },
    'resources/templates/list': { resourceTemplates: [] }
  }[method] ?? {}
  console.log(JSON.stringify({ jsonrpc: '2.0', id, result }))
}
