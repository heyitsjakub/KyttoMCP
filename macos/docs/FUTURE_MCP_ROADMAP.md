# KyttoMCP — roadmap

The one place for what comes next: ideas for the next version, deferred
candidates and known gaps. Everything here is a candidate, not a commitment —
good places to contribute. Revalidate protocol, client and related-tool behavior
before implementing any of it. What already shipped is in
[`CHANGELOG.md`](../../CHANGELOG.md), not here.

Keep section numbers stable for existing references. Leave gaps when removing
completed work and append new sections at the end.

## Next version — candidates

### Next — Copilot Global on macOS and Windows

Items 2 and 3 shipped in 1.1. Item 1 has not started.

Two VS Code reports describe confusion about [where a server was saved](https://github.com/microsoft/vscode/issues/352525)
and [why it disappeared after migration](https://github.com/microsoft/vscode/issues/352716).

**First step on each OS** — Add a test server through Copilot Global. Record
the file it writes and take a snapshot of the legacy VS Code profile. Check
whether [Kytto 1.0.9.7](https://github.com/heyitsjakub/KyttoMCP/releases)
finds the server and can edit one setting. Reopen the file and verify that
the edit persisted, all other settings survived and the legacy profile
remained byte-for-byte unchanged.

If either platform lacks that support, item 1 alone is enough for the next release.
Keep Linux and additional clients out of scope.

1. **Show Copilot Global separately in the matrix.** Keep the legacy VS Code
   profile distinct, even when both contain a server with the same name.
   Show the exact file path for each server. Write only to the selected file,
   preserve existing settings and never migrate automatically.
2. **Check OpenCode v2 compatibility.** Test loading, editing and disabling a
   server in both the [new format](https://opencode.ai/docs/mcp-servers/)
   and the legacy format. Only change support if a test exposes a gap.
   Defer the fix to the next update if it broadens the release scope.
   **Fixed in 1.1 on both platforms:** servers under `mcp.servers` were not
   found, and switching off the false `servers` row made OpenCode v2 ignore
   the whole map. Still open: v2's `permissions` rules are not read, so a rule
   there can override a tool switch, and a global `opencode.jsonc` needs a
   path override.
3. **Separate configuration from check results in the matrix.** Show
   “Configured” or “Disabled” independently of “Last check passed”.
   Explain that a successful Kytto check does not confirm that the current
   client session sees the server.
   **Done in 1.1** in the shared web UI, and looked at in both apps.

### Other candidates

- **Tool risk evidence** (§22). Explore a local advisory view and follow the
  mcpward draft before deciding on interoperability.
- **Context cost, the rest** (§16): verify behavior for additional clients
  and investigate session measurements with reliable client evidence.
- **`kytto` command-line tool** to switch a profile or a server from a terminal
   or hook ([claude-code#10447](https://github.com/anthropics/claude-code/issues/10447)).
- **Import from MCP Router**, which reportedly ended support on 2026-09-18
   (claim from a competitor's site; verify first).
- Later: Linux ([#2](https://github.com/heyitsjakub/KyttoMCP/issues/2)),
   Firewall rules (§5), cost limits (§6), Focused Inspector (§10),
   organization-managed inventory (§13).

### Bugs and reliability

Fixing bugs and reliability problems is also a priority for the next version.
Review reports and known gaps (§19), verify which still reproduce in the
current macOS and Windows builds, and record confirmed issues here. Prioritize
crashes, configuration or data loss, and failures in everyday workflows such
as discovery, health checks, and saving or undoing changes. Verify each fix on
the affected platform before release.

The macOS Add Server UI test still logs main-thread and thread-priority
warnings. During a separate 45-second Instruments recording of the Debug app,
filtering the matrix, entering a name and command, and closing the form worked.
Instruments recorded zero potential hangs at its 250 ms threshold.

## 5. Local MCP Firewall

**Problem:** MCP clients commonly expose every configured tool without a useful
per-tool policy layer. Tool annotations are optional and untrusted, while prompt
injection and tool poisoning can turn a broad permission into an unintended
write or data transfer.

**Candidate scope:** Gateway rules with `allow`, `ask` and `block`, keyed by
route, tool, client and profile. Approval timeouts default to deny. Rules inspect
actual arguments but never persist them by default. Destructive or unknown tools
cannot be replayed automatically.

**Dependencies:** Live Activity must first prove gateway compatibility and
reliable request correlation. Requires a native approval surface that cannot be
bypassed by the web layer.

## 6. Cost controls and rate limits

**Problem:** A model cannot see the user's bill and may repeatedly call a paid
tool inside a loop.

**Candidate scope:** per-server and per-tool daily limits, repeated-call loop
detection, cooldowns, optional user-supplied unit prices and hard failure after a
limit. Enforcement belongs in Gateway below the model.

**Dependencies:** Firewall policy engine and durable metadata-only counters.

## 7. Configuration history and conflict attribution

**Problem:** Client updates and other applications can move, overwrite or
rewrite MCP configuration. A backup alone does not explain what changed.

**Candidate scope:** semantic server diff, timestamp, best-effort process/source
attribution, conflict timeline and restore-one-server. Alert when a server's
launch definition (command, arguments, environment) changes outside Kytto.
Preserve the existing digest guard and never lock a client-owned file.

**Dependencies:** extend the existing watcher and backup store; determine what
attribution macOS and Windows can provide without elevated permissions.

## 8. Remote MCP and OAuth assistant

**Problem:** Streamable HTTP, legacy SSE, OAuth discovery and client support vary.
Users currently add wrapper processes to make remote servers work in stdio-only
clients.

**Candidate scope:** clearly-labelled SSE compatibility, bearer/custom headers,
discovery diagnostics, TLS/server identity checks and an optional local bridge
for clients that only support stdio.

**Dependencies:** revalidate the current MCP authorization specification and
each supported client's transport capabilities. Keep tokens in Keychain or the
Windows Credential Manager.

## 9. Safe Registry Installer

**Problem:** A generic catalog is crowded and does not establish package safety.
Users need to know what will run and what will change across their clients.

**Candidate scope:** official MCP Registry source, namespace ownership and
version display, optional pinning, command preview, required-secret list,
pre-install health check, contract snapshot and a multi-client config diff before
commit. Never present registry presence as a security guarantee.

**Dependencies:** Contract Guard and MCP Doctor. Recheck registry validation and
package-manager behavior before executing anything.

## 10. Focused Inspector

**Problem:** Users need a quick way to reproduce one broken tool call without
installing a separate developer suite.

**Candidate scope:** schema-generated argument form, manual tool invocation,
result/timing/raw JSON-RPC display, resource/prompt inspection and saved smoke
tests. Keep this diagnostic and small; do not compete with full MCP development
and evaluation products.

**Dependencies:** Gateway request path, explicit warnings for mutating tools and
the future Firewall approval model.

## 11. Custom configuration sources and client families

**Observed need:** Some users run several fast-moving MCP clients and forks
beyond Kytto's eight built-in clients. Adding every product name to the fixed
client registry would be brittle, and one compatible configuration format may
cover several related clients.

**Candidate scope:** Explore automatic client-family discovery and optional
writes to custom sources. Use the normal preview, digest guard, backup and atomic-write
pipeline. Unknown or ambiguous structures remain read-only. Keep this distinct
from the existing path override, which only relocates a built-in client's known
configuration format.

**Validation before implementation:** Collect redacted path and schema examples,
confirm that each candidate actually supports MCP, and group compatible clients
by tested format rather than by assumed fork ancestry. Do not recursively scan
the user's home directory or repositories for unknown configuration files.

## 12. User, profile and workspace configuration scopes

**Observed need:** A server may be available globally, in one client profile or
only inside a particular workspace. Flattening these sources into one client
column can make Kytto overstate where a server is available. Repository configs
are also an attack path: the strutil-core worm (November 2026, [Socket
analysis](https://socket.dev/blog/shai-hulud-descendant-malicious-ruby-gem))
commits `.cursor/mcp.json`, `.claude/settings.json`, `AGENTS.md`, `CLAUDE.md` and
`.vscode/tasks.json` into repositories.

Watch explicitly selected folders for newly added configuration files.
Verify client precedence rules before extending conflict resolution. Preserve
the exact source path in backups. Never crawl arbitrary projects or start
repository-only servers automatically.

## 13. Organization-managed and hosted MCP inventory

**Observed need:** Claude Team organization connectors and hosted agents do not
necessarily exist in the local files Kytto reads. Treating them as missing local
clients would give users the wrong explanation of their setup.

**Candidate scope:** Research a separately labelled, read-only inventory for
remote or organization-managed MCP connections, but only where the provider
offers a documented and permissioned API or local source. Show ownership,
availability and authentication state without importing credentials or
claiming that Kytto can edit organization policy.

**Dependencies:** Provider-supported discovery, explicit account consent, secure
token storage and a clear boundary from the Remote MCP transport/OAuth work in
section 8. Never scrape a signed-in web session or infer organization state from
local configuration alone.

## 16. Context cost: full catalog vs. what a session loads

**Problem:** Kytto shows the estimated token cost of every tool's full
definition, summed per server and per client for the servers that are switched
on. That is the cost if every tool loads. Clients increasingly defer MCP tools
behind tool search instead — Claude Code does by default (see the notes in
`ClientRegistry.swift`) — so the full number can overstate what a session
actually pays, and users cannot tell whether to switch tools off or let search
handle it. Requested by a user on X on 2026-11-09: "show two
numbers: the cost if every tool loads and the cost for what this session
actually loaded". Overlaps with issue
[#3](https://github.com/heyitsjakub/KyttoMCP/issues/3) (label deferred loading
in the context estimate), which is still open.

**Candidate scope:**

- Verify upfront loading behavior for additional clients. Keep the estimate
  unknown when there is insufficient evidence.
- **Actually loaded in a session**, where Kytto can know it without guessing:
  - Gateway mode already sees `tools/list` and every `tools/call` on its routes,
    so Live Activity can count which tools a session used — metadata only, never
    arguments or results.
  - Client session logs (for example Claude Code transcripts) might record which
    tools were pulled in through search. Research only: opt-in, read-only,
    nothing stored, and dropped if the logs do not say it reliably.
- Never present an estimate as a measurement; keep the `~` marker and say where
  each number comes from.

**Dependencies:** verify per client what is loaded before a search and whether
that changes by model; Gateway request correlation from Live Activity; the same
`cl100k_base` tokenizer for both numbers so they are comparable.

## 19. Failure handling — what is still thin

- **Gateway findings need the journal.** A server that fails only inside a
  client that does not go through Gateway mode is still invisible to Kytto.
- **Restart now checks from outside.** Kytto starts the changed servers itself;
  it cannot see whether the client connected to them. Client log parsing would
  be the only way, and is deliberately not done.
- **Undo for a profile is per switch**, not a file restore, so a config edited
  by something else in between is refused by the digest guard like any write.
- **Retry after "changed on disk"** is offered for a switch in the matrix. Other
  writes offer Refresh only.

## 20. Open feedback and design considerations

- **Scanner coverage.** Test whether the scanner flags instructions to skip
  approval. Include benign descriptions of approval behavior as counterexamples
  and keep findings advisory.
- **Discovery coverage (§11, §13).** Explain which sources are built in,
  attached read-only or hosted. Require a current setup and a redacted format
  example before selecting another adapter.
- A successful Kytto check should say when it ran and what it checked. It must
  not imply that the target client is currently connected or that the server is
  safe. Preserve the distinction between configured, checked and observed use.
- Secret management should distinguish replacing matching local values from
  revoking or issuing a key at its provider. The 4 and 14 November records
  reinforce clarity and discoverability of an existing feature, not demand for
  a new credential service.
- Preserve the local, account-free workflow, previews, backups and Undo when
  expanding coverage. The marketing material does not justify cloud sync,
  automatic server execution or automatic blocking as next-version defaults.

## 22. Explore tool risk evidence with mcpward

Prototype an advisory tool detail that shows effect and whether a tool
interacts with external systems as separate fields. Label the evidence behind
each value, distinguishing server-declared annotations from Kytto's own
findings. Default to unknown when evidence is absent. Treat the shared
manifest as research while the format is still a draft. Decide on import or
export after both native implementations can agree on contract identity
against common test vectors. [Original discussion](https://github.com/TsvetanG2/mcpward/discussions/83) · [Draft RFC](https://github.com/TsvetanG2/mcpward/discussions/98)
