import path from "node:path"

const source = path.resolve(process.argv[2] ?? "D:/QQAI-HarnessBuild/recovered-20261027/opencode-source-v1.19.4")
const output = process.argv[3] ?? "D:/QQ-AI-Assistant/Toolchain/OpenCode/1.19.4-qqai.3/qqai-opencode.exe"
const buildRoot = path.resolve("D:/QQAI-HarnessBuild")
const managedRoot = path.resolve("D:/QQ-AI-Assistant")
const within = (root: string, candidate: string) => {
  const relative = path.relative(root, candidate)
  return relative === "" || (!relative.startsWith("..") && !path.isAbsolute(relative))
}
if (!within(buildRoot, source) || within(managedRoot, source))
  throw new Error("Source and dependency workspace must stay under D:/QQAI-HarnessBuild, outside the managed runtime.")
const cache = path.resolve(process.env.BUN_INSTALL_CACHE_DIR ?? path.join(buildRoot, "cache/bun"))
if (!within(buildRoot, cache) || within(managedRoot, cache))
  throw new Error("Bun dependency cache must stay outside the managed runtime.")
process.env.BUN_INSTALL_CACHE_DIR = cache
process.env.TEMP = path.join(buildRoot, "temp")
process.env.TMP = process.env.TEMP
await Bun.write(path.join(process.env.TEMP, ".build-owned"), "qqai-harness-build-temp\n")
process.chdir(source)
await Bun.write(path.join(path.dirname(output), ".build-owned"), "qqai-opencode-v1.19.4\n")
const build = await Bun.build({
  entrypoints: [path.join(source, "packages/opencode/src/qqai-headless.ts")],
  conditions: ["bun", "node"],
  tsconfig: path.join(source, "packages/opencode/tsconfig.json"),
  format: "esm",
  minify: true,
  sourcemap: "none",
  external: ["node-gyp"],
  compile: {
    target: "bun-windows-x64",
    outfile: output,
    autoloadBunfig: false,
    autoloadDotenv: false,
    autoloadTsconfig: false,
    autoloadPackageJson: false,
    execArgv: ["--use-system-ca", "--"],
  },
  files: { "opencode-web-ui.gen.ts": "export default null" },
  define: {
    OPENCODE_VERSION: JSON.stringify("1.19.4-qqai.3"),
    OPENCODE_CHANNEL: JSON.stringify("qqai-private"),
    OPENCODE_MODELS_DEV: "{}",
    OPENCODE_LIBC: JSON.stringify(""),
    FFF_LIBC: JSON.stringify("gnu"),
  },
})
if (!build.success) {
  build.logs.forEach((log) => console.error(log))
  process.exit(1)
}
console.log(JSON.stringify({ executable: output, bytes: (await Bun.file(output).stat()).size }))
