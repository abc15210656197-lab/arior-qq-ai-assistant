let pending = ""
process.stdin.setEncoding("utf8")
process.stdin.on("data", (chunk) => {
  pending += chunk
  for (;;) {
    const next = pending.indexOf("\n")
    if (next < 0) break
    const line = pending.slice(0, next)
    pending = pending.slice(next + 1)
    if (!line.trim()) continue
    const request = JSON.parse(line)
    if (request.id === undefined) continue
    const result = request.method === "initialize" ? {
      protocolVersion: "2024-11-05", capabilities: { tools: {} }, serverInfo: { name: "qqai-synthetic", version: "1" },
    } : request.method === "tools/list" ? {
      tools: [{ name: "read_page", description: "Read one bounded synthetic archive page", inputSchema: {
        type: "object", properties: { cursor: { type: "integer" } }, required: ["cursor"],
      } }],
    } : request.method === "tools/call" ? {
      content: [{ type: "text", text: request.params?.arguments?.cursor === 999 ? "SYNTHETIC_OVERSIZE_PRIVATE_".repeat(512) : "SYNTHETIC_ARCHIVE_TOOL_RESULT_7f91" }], isError: false,
    } : {}
    process.stdout.write(JSON.stringify({ jsonrpc: "2.0", id: request.id, result }) + "\n")
  }
})
