# Agent Runtime Schema

Schema for LLM runtime trust-domain and MCP server configuration.

## System-browser MCP OAuth callbacks

Leave `connection.callbackUrlTemplate` unset to use the normal IPv4 loopback
callback with an OS-assigned port and `/callback` path. Only configure an
override when the approved OAuth application's owner has verified the native
client flow and callback registration. The template will not change the
configured client or register a callback on the provider.

Use `http://127.0.0.1:{port}/return` only if the registration permits a dynamic
loopback port. Use a literal registered port (for example,
`http://127.0.0.1:49152/return`) if it requires one. The port component is the
only place `{port}` can appear. The path and any fixed query are literal;
fixed query keys must be unique and cannot be OAuth response keys. Unsupported
hosts, schemes, or spellings that the OAuth SDK would rewrite are rejected
before sign-in. A busy fixed port never falls back to a different port.
If a registration has a platform-specific callback, put its template in
`connection.callbackUrlTemplateByPlatform` under `windows`, `macos`, or `linux`.
A missing or blank entry uses `callbackUrlTemplate`; a missing or blank default
uses automatic loopback. A nonblank invalid entry fails rather than falling back.

If the browser rejects the redirect, contact the registration owner before
retrying. Restart sign-in from the chat after correcting the provider
registration, or cancel and recreate the session after editing the saved MCP
connection (running sessions use a materialized connection snapshot).
