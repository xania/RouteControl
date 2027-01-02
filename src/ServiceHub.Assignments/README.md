# Assignments

Reference the library from an ASP.NET Core host. Register the host's authentication
and authorization, its actor, workspace access and provider eligibility adapters,
and call `AddAssignments` with a dedicated private storage directory and the
source-owned type descriptors. Call `MapAssignments` to install the UI and JSON
API under `/workspaces/{workspaceId}/assignments`. Store the SQLite directory
outside public file serving and reuse it across host restarts.

Each source owns a stable type GUID and can invoke the scoped
`AssignmentOperations.CreateDraft` contract from its feature route. The module
resolves the current actor through the host and requires workspace access.
Sources can pass opaque references. The module stores these privately and does
not fetch their contents. An attachment adapter contract is reserved for
authorized resource access in a follow-up.

Publication requires a separately entered discovery title and summary. The
owner approves these fields and must leave sensitive information out of them.
Discovery requires workspace access and provider eligibility for the type.
Handlers and discovery receive the assignment and type GUIDs and the approved
summary fields. Hosts should keep request and response bodies out of logs.

The lifecycle is draft, published, then withdrawn. Only the owner can mutate
the lifecycle. Repeating a successful publish or withdrawal preserves its
result, and withdrawal is terminal. SQLite owns the state transition and returns
an event only for the winning publish operation. The HTTP routes dispatch that
event after commit. A host composing its own publication route must pass the
returned event to the publisher at that boundary.

Register `IAssignmentPublishedHandler` explicitly to react to publication.
Delivery is in-process and best-effort after commit. A process or handler failure
can leave a successful publication without a notification. Retrying a publication
does not redeliver its event.
