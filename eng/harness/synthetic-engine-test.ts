import assert from "node:assert/strict"
import path from "node:path"
import { mkdir, readdir, readFile } from "node:fs/promises"
import { Database } from "bun:sqlite"

const exe = process.argv[2] ?? "D:/QQ-AI-Assistant/Toolchain/OpenCode/1.19.4-qqai.1/qqai-opencode.exe"
const bun = "D:/QQ-AI-Assistant/Toolchain/Bun/1.4.4/bun.exe"
const root = path.join("D:/QQ-AI-Assistant/Temp", `harness-synthetic-${Date.now()}`)
const password = "synthetic-password-00000000000000000000000000000000"
const canary = "QQAI_SYNTHETIC_PRIVATE_CANARY_6e7178d66"
const modes = new Map<string, string>()
const requests: { message: string; session: string; tools: string[]; image: boolean; compact: boolean }[] = []
const events: Record<string, unknown>[] = []
let providerAborted = false
let streamDeltas = 0
let compactRequests = 0
let toolRequests = 0
let readyPort = 0
let seededHighUsage = false
let stderr = ""
let child: ReturnType<typeof Bun.spawn> | undefined

function chunk(content: unknown) { return `data: ${JSON.stringify(content)}\n\n` }
const gateway = Bun.serve({ hostname: "127.0.0.1", port: 0, async fetch(request) {
  if (new URL(request.url).pathname !== "/v1/chat/completions") return new Response("not found", { status: 404 })
  const body = await request.json() as any
  const message = request.headers.get("x-qqai-user-message-id") ?? ""
  const session = request.headers.get("x-opencode-session-id") ?? ""
  assert(modes.has(message), `Unknown immutable question lease ${message}`)
  assert(session.startsWith("ses"))
  assert.equal(request.headers.get("authorization"), "Bearer synthetic-dummy")
  const mode = modes.get(message)!
  const tools = (body.tools ?? []).map((tool: any) => tool.function?.name)
  const compact = tools.length === 0
  if (compact) compactRequests++
  requests.push({ message, session, tools, compact, image: JSON.stringify(body.messages).includes("data:image/png;base64,") })
  const id = `chatcmpl_${requests.length}`
  const payload = (delta: unknown, reason: string | null = null) => ({
    id, object: "chat.completion.chunk", created: 1, model: "synthetic", choices: [{ index: 0, delta, finish_reason: reason }],
  })
  return new Response(new ReadableStream({ start(controller) {
    const send = (value: unknown) => controller.enqueue(new TextEncoder().encode(chunk(value)))
    send(payload({ role: "assistant" }))
    if (mode === "abort") {
      const timer = setInterval(() => { try { send(payload({ content: "waiting " })) } catch { clearInterval(timer) } }, 50)
      request.signal.addEventListener("abort", () => { providerAborted = true; clearInterval(timer); try { controller.close() } catch {} }, { once: true })
      return
    }
    const hadTool = body.messages.some((item: any) => item.role === "tool")
    if ((mode === "tool" || mode === "oversize") && !hadTool) {
      const name = tools.find((name: string) => name?.endsWith("read_page"))
      assert(name, `MCP read_page missing from tools: ${tools.join(",")}`)
      toolRequests++
      send(payload({ tool_calls: [{ index: 0, id: "call_synthetic_1", type: "function", function: { name, arguments: mode === "oversize" ? '{"cursor":999}' : '{"cursor":0}' } }] }))
      send(payload({}, "tool_calls"))
    } else {
      send(payload({ content: compact ? "SYNTHETIC_COMPACTION_SUMMARY " : "SYNTHETIC_" }))
      send(payload({ content: hadTool ? "TOOL_OK" : "ANSWER_OK" }))
      send(payload({}, "stop"))
    }
    const high = mode === "seed" && !seededHighUsage && !compact
    if (high) seededHighUsage = true
    send({ id, object: "chat.completion.chunk", created: 1, model: "synthetic", choices: [], usage: {
      prompt_tokens: high ? 8000 : 100, completion_tokens: 20, total_tokens: high ? 8020 : 120,
    } })
    controller.enqueue(new TextEncoder().encode("data: [DONE]\n\n"))
    controller.close()
  } }), { headers: { "Content-Type": "text/event-stream" } })
} })

const environment = (work: string) => ({
  SystemRoot: process.env.SystemRoot ?? "C:/Windows", WINDIR: process.env.WINDIR ?? "C:/Windows",
  PATH: `${path.dirname(bun)};C:/Windows/System32`, USERPROFILE: path.join(work, "home"), HOME: path.join(work, "home"),
  APPDATA: path.join(work, "appdata"), LOCALAPPDATA: path.join(work, "localappdata"),
  XDG_DATA_HOME: path.join(work, "data"), XDG_CONFIG_HOME: path.join(work, "config"),
  XDG_CACHE_HOME: path.join(work, "cache"), XDG_STATE_HOME: path.join(work, "state"),
  TEMP: path.join(work, "tmp"), TMP: path.join(work, "tmp"),
  QQAI_PRIVATE_MODE: "1", QQAI_PRIVATE_RESTORE_STDIN: "1", QQAI_PRIVATE_PORT: "0",
  QQAI_PRIVATE_MODELS: '["synthetic/synthetic"]', OPENCODE_SERVER_PASSWORD: password,
  OPENCODE_CONFIG_CONTENT: JSON.stringify({
    model: "synthetic/synthetic", small_model: "synthetic/synthetic", default_agent: "qqai",
    provider: { synthetic: { npm: "@ai-sdk/openai-compatible", name: "Synthetic only", options: {
      baseURL: `http://127.0.0.1:${gateway.port}/v1`, apiKey: "synthetic-dummy",
    }, models: { synthetic: { name: "Synthetic", tool_call: true, attachment: true,
      modalities: { input: ["text", "image"], output: ["text"] }, limit: { context: 4096, output: 256 } } } } },
    enabled_providers: ["synthetic"], permission: { "*": "deny", "qqarchive_*": "allow" },
    agent: { qqai: { mode: "primary", permission: { "*": "deny", "qqarchive_*": "allow" } } },
    mcp: { qqarchive: { type: "local", command: [bun, "--no-env-file", path.join(import.meta.dir, "synthetic-mcp.ts")], enabled: true } },
    compaction: { auto: true, reserved: 128, prune: false },
  }),
})

async function start(name: string, checkpoint?: Uint8Array) {
  const work = path.join(root, name)
  await mkdir(work, { recursive: true })
  child = Bun.spawn([exe], { cwd: work, env: environment(work), stdin: "pipe", stdout: "pipe", stderr: "pipe" })
  child.stdin.write(checkpoint ?? new Uint8Array())
  child.stdin.end()
  stderr = ""
  void new Response(child.stderr).text().then((text) => { stderr += text })
  const reader = child.stdout.getReader()
  const first = await Promise.race([reader.read(), Bun.sleep(30000).then(() => { throw new Error(`START_TIMEOUT ${stderr}`) }), child.exited.then((code) => { throw new Error(`START_EXIT ${code}: ${stderr}`) })])
  const ready = JSON.parse(new TextDecoder().decode(first.value).trim())
  assert.equal(ready.type, "qqai.ready")
  assert.equal(ready.hostname, "127.0.0.1")
  readyPort = ready.port
  reader.releaseLock()
  console.log(JSON.stringify({ check: "start", port: readyPort, run: name }))
}

const headers = () => ({ Authorization: `Basic ${Buffer.from(`opencode:${password}`).toString("base64")}`, "Content-Type": "application/json" })
async function api(route: string, data?: unknown, extraHeaders?: Record<string, string>) {
  const response = await fetch(`http://127.0.0.1:${readyPort}${route}`, { method: data === undefined ? "GET" : "POST", headers: {...headers(), ...extraHeaders}, ...(data === undefined ? {} : { body: JSON.stringify(data) }) })
  if (!response.ok) throw new Error(`API ${route} ${response.status}: ${await response.text()}`)
  if (response.status === 204) return undefined
  return response.json() as Promise<any>
}
async function wait(predicate: () => Promise<boolean> | boolean, label: string, ms = 20000) {
  const until = Date.now() + ms
  while (Date.now() < until) { if (await predicate()) return; await Bun.sleep(60) }
  throw new Error(`WAIT_TIMEOUT ${label}: ${stderr}`)
}
async function prompt(session: string, mode: string, text = canary, extraParts: unknown[] = []) {
  const messageID = `msg_synthetic_${mode}_${Date.now()}`
  modes.set(messageID, mode)
  await api(`/session/${session}/prompt_async`, { messageID, agent: "qqai", model: { providerID: "synthetic", modelID: "synthetic" }, system: "Synthetic test only.", parts: [{ type: "text", text }, ...extraParts] })
  await wait(async () => {
    const list = await api(`/session/${session}/message`)
    const statuses = await api("/session/status")
    return statuses[session]?.type !== "busy" && statuses[session]?.type !== "retry" && list.some((entry: any) => entry.info.role === "assistant" && entry.info.parentID === messageID && entry.info.time?.completed)
  }, mode)
  return { messageID, messages: await api(`/session/${session}/message`) }
}
async function files(dir: string): Promise<string[]> {
  const entries = await readdir(dir, { withFileTypes: true }).catch(() => [])
  return (await Promise.all(entries.map((entry) => entry.isDirectory() ? files(path.join(dir, entry.name)) : [path.join(dir, entry.name)]))).flat()
}

try {
  await start("first")
  const unauth = await fetch(`http://127.0.0.1:${readyPort}/qqai/private/checkpoint`)
  assert.equal(unauth.status, 401)
  assert.equal((await fetch(`http://127.0.0.1:${readyPort}/not-a-route`, { headers: headers() })).status, 404)
  const eventAbort = new AbortController()
  const eventResponse = await fetch(`http://127.0.0.1:${readyPort}/event`, { headers: headers(), signal: eventAbort.signal })
  void (async () => {
    let buffer = ""
    for await (const value of eventResponse.body!) {
      buffer += new TextDecoder().decode(value)
      let end: number
      while ((end = buffer.indexOf("\n\n")) >= 0) {
        const frame = buffer.slice(0, end); buffer = buffer.slice(end + 2)
        const data = frame.split("\n").find((line) => line.startsWith("data:"))?.slice(5).trim()
        if (!data) continue
        const event = JSON.parse(data)
        events.push(event)
        if (event.type === "message.part.delta") streamDeltas++
      }
    }
  })().catch(() => {})
  const session = await api("/session", { title: "Synthetic private session" })
  const basic = await prompt(session.id, "basic")
  assert(JSON.stringify(basic.messages).includes("SYNTHETIC_ANSWER_OK"))
  assert(streamDeltas > 0)
  console.log(JSON.stringify({ check: "session-and-stream", deltas: streamDeltas }))
  const imageSession = await api("/session", { title: "Synthetic exact image" })
  await prompt(imageSession.id, "image", "Synthetic selected visual only", [{ type: "file", mime: "image/png", filename: "synthetic.png",
    url: "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aL1sAAAAASUVORK5CYII=" }])
  assert(requests.some((request) => request.message.startsWith("msg_synthetic_image_") && request.image))
  console.log(JSON.stringify({ check: "native-image-without-second-normalization" }))
  const tool = await prompt(session.id, "tool")
  assert.equal(toolRequests, 1)
  assert(JSON.stringify(tool.messages).includes("SYNTHETIC_ARCHIVE_TOOL_RESULT_7f91"))
  assert(JSON.stringify(tool.messages).includes("SYNTHETIC_TOOL_OK"))
  console.log(JSON.stringify({ check: "mcp-tool", calls: toolRequests }))
  const oversizeSession = await api("/session", { title: "Synthetic oversized tool" })
  const oversize = await prompt(oversizeSession.id, "oversize")
  assert(JSON.stringify(oversize.messages).includes("QQAI_TOOL_OUTPUT_REQUIRES_BOUNDED_PAGINATION"))
  assert(!JSON.stringify(oversize.messages).includes("SYNTHETIC_OVERSIZE_PRIVATE_"))
  console.log(JSON.stringify({ check: "oversized-tool-rejected-without-disk" }))
  const manual = await api("/session", { title: "Synthetic prior-dialogue memory" })
  const manualID = `msg_synthetic_manual_${Date.now()}`
  modes.set(manualID, "manual")
  const beforeManual = requests.length
  await api(`/session/${manual.id}/message`, { messageID: manualID, noReply: true, agent: "qqai",
    model: {providerID:"synthetic",modelID:"synthetic"}, system:"Synthetic prior dialogue, never source evidence.",
    parts:[{type:"text",text:canary+" synthetic older dialogue to compact"}] })
  assert.equal(requests.length, beforeManual, "Admitting prior dialogue must not call a model")
  const invalidManual = await fetch(`http://127.0.0.1:${readyPort}/session/${manual.id}/summarize`, {method:"POST",
    headers:{...headers(),"x-qqai-user-message-id":"msg_unknown_not_admitted"},
    body:JSON.stringify({providerID:"synthetic",modelID:"synthetic",auto:false})})
  assert.equal(invalidManual.status, 400)
  assert.equal(requests.length, beforeManual, "Unknown origin must not call a model")
  await api(`/session/${manual.id}/summarize`, {providerID:"synthetic",modelID:"synthetic",auto:false},
    {"x-qqai-user-message-id":manualID})
  const manualMessages = await api(`/session/${manual.id}/message`)
  assert(manualMessages.some((entry:any)=>entry.info.role==="assistant" && entry.info.summary===true && entry.info.time?.completed))
  assert(requests.slice(beforeManual).length>0)
  assert(requests.slice(beforeManual).every((entry)=>entry.message===manualID && entry.session===manual.id))
  console.log(JSON.stringify({check:"manual-history-compaction",admissionCallsModel:false,unknownOriginRejected:true,immutableOrigin:true}))
  await prompt(session.id, "seed")
  await prompt(session.id, "compaction")
  assert(compactRequests > 0)
  assert(requests.filter((r) => r.message.startsWith("msg_synthetic_seed")).length >= 3)
  console.log(JSON.stringify({ check: "compaction", calls: compactRequests, immutableOrigin: true }))
  const abortID = `msg_synthetic_abort_${Date.now()}`
  modes.set(abortID, "abort")
  await api(`/session/${session.id}/prompt_async`, { messageID: abortID, agent: "qqai", parts: [{ type: "text", text: "synthetic abort" }] })
  await wait(() => requests.some((r) => r.message === abortID), "abort started")
  await api(`/session/${session.id}/abort`, {})
  await wait(() => providerAborted, "provider cancel")
  console.log(JSON.stringify({ check: "abort", upstreamCancelled: providerAborted }))
  const snapshot = await fetch(`http://127.0.0.1:${readyPort}/qqai/private/checkpoint`, { headers: headers() })
  assert.equal(snapshot.status, 200)
  assert.equal(snapshot.headers.get("cache-control"), "no-store")
  const bytes = new Uint8Array(await snapshot.arrayBuffer())
  assert.equal(Buffer.from(bytes.subarray(0, 16)).toString(), "SQLite format 3\0")
  const db = Database.deserialize(bytes)
  assert.equal(db.query("PRAGMA integrity_check").get()?.integrity_check, "ok")
  db.close()
  eventAbort.abort()
  child!.kill(); await child!.exited
  const firstFiles = await files(path.join(root, "first"))
  for (const file of firstFiles) {
    const data = await readFile(file)
    assert(!data.includes(Buffer.from(canary)), `Plaintext canary leaked into ${file}`)
    assert(!/\.(db|sqlite)(-wal|-shm)?$/i.test(file), `Disk database found ${file}`)
    assert(!file.includes("tool-output"), `Tool output found ${file}`)
    assert(!file.endsWith("opencode.log"), `Log found ${file}`)
  }
  await start("restored", bytes)
  bytes.fill(0)
  const restored = await api(`/session/${session.id}/message`)
  assert(JSON.stringify(restored).includes(canary))
  assert(JSON.stringify(restored).includes("SYNTHETIC_TOOL_OK"))
  await prompt(session.id, "restored-write")
  console.log(JSON.stringify({ check: "checkpoint-restore-and-no-plaintext", bytes: snapshot.headers.get("content-length"), files: firstFiles.map((file) => path.relative(root, file)), sessionRestored: true }))
  console.log(JSON.stringify({ success: true, executable: exe, testRoot: root, requests: requests.length, eventTypes: [...new Set(events.map((event) => event.type))] }))
} catch (error) {
  console.error(error)
  console.error(JSON.stringify({ stderr, recentEvents: events.slice(-3), requests: requests.slice(-8) }))
  process.exitCode = 1
} finally {
  child?.kill()
  gateway.stop(true)
}
