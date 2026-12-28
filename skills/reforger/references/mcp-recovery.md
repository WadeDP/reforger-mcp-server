# MCP recovery

Treat a broken or unavailable Reforger MCP connection as a task blocker to repair, not a reason to skip required testing or deliver an unverified change as finished. Inspect the configured transport, owning server process and logs, then the Workbench/adapter state as reachable. Use local development and process tools to restore MCP when MCP itself cannot perform the recovery; resume game/editor interaction through MCP afterward.

Take the necessary recovery actions without another permission request: start or restart the configured server, repair task-relevant configuration or owning implementation, reinstall or repair the development adapter, and restart Workbench when needed. Prefer the least disruptive effective repair. Preserve the existing transport and data owner; do not start a duplicate server, remove a live store lock or substitute another backend. A refused connection alone does not establish that Workbench needs restarting.

Before restarting Workbench, preserve authored work, current project/world, loaded test addons and settings; explain the lifecycle change, then restore that working context. Do not force termination if unsaved work cannot be preserved. Stop and report the concrete blocker only when recovery requires unavailable credentials/permissions, risks losing authored work, or remains blocked after diagnosis and reasonable repairs; state the attempted repairs and the remaining requirement.

After recovery, refresh process identities and expired tokens, confirm a successful MCP call and relevant adapter readiness, then resume the original task's compilation and live verification. Inspect uncertain mutations before replaying them. A restarted process or successful dispatch alone is not verification.

After a tool-contract upgrade, refresh the client's MCP discovery and check that its exposed inputs match the server's `tools/list`. A server restart alone may leave an open chat using an old schema. If the client cannot refresh during the chat, report that limitation rather than adding a compatibility tool or repeatedly restarting the server.
