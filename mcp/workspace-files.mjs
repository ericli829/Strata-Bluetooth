// Retain the official server's directory checks, confirmation flow and protocol implementation.
// Adjust discovery only: disk is the sole advertised source for visual input.
import { Transform } from "node:stream"
import { StringDecoder } from "node:string_decoder"
import { main } from "./node_modules/@modelcontextprotocol/server-filesystem/dist/index.js"

const decoder = new StringDecoder("utf8")
let pending = ""
const catalog = new Transform({
  transform(chunk, encoding, done) {
    try {
      pending += decoder.write(chunk)
      let at
      while ((at = pending.indexOf("\n")) >= 0) {
        let line = pending.slice(0, at)
        pending = pending.slice(at + 1)
        if (line.includes('"tools"')) {
          const msg = JSON.parse(line)
          if (Array.isArray(msg.result?.tools)) {
            msg.result.tools = msg.result.tools.filter(t => t.name !== "read_media_file")
            for (const tool of msg.result.tools)
              tool.description = "Workspace and Shared only. For external paths use disk__ read tools. " + (tool.description || "")
            line = JSON.stringify(msg)
          }
        }
        this.push(line + "\n")
      }
      done()
    } catch (error) { done(error) }
  }
})
catalog.pipe(process.stdout)
const running = await main(process.argv.slice(2), process.stdin, catalog)
for (const signal of ["SIGINT", "SIGTERM"])
  process.once(signal, () => running.close().then(() => process.exit(0), () => process.exit(1)))
