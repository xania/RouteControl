# Version 1 demo snapshot

[v1.json](v1.json) contains only fictional demo data. The top-level object contains `version: 1` and four arrays. Unknown and duplicate JSON properties are invalid.

The optional `formsTemplate` object supplies a published sample catalog entry with
`title`, `description`, `terms`, and a supported sample `version`. The Forms module
generates the template ID during the build. Each generation has its own Forms
database and starts without saved instances.

| Array | Fields |
| --- | --- |
| `profiles` | `id`, `name`. The builder derives an identity from the ID under a reserved synthetic issuer. |
| `workspaces` | `id`, stable public `key`, `name`, `note`. The central registry stores the ID and name. Only the corresponding workspace file contains the note. |
| `memberships` | `profileId`, `workspaceId`, `role` (`administrator` or `member`). The first declared administrator of each workspace authorizes offline demo invitation creation. |
| `offers` | `id`, `ownerId` referencing a profile, fictional publication instant `publishedAt`, and `details` matching the freight offer draft. The global marketplace stores offers once. |

IDs are nonzero GUIDs and unique within each entity array. Membership pairs and workspace keys are unique. Keys start with a lowercase ASCII letter and contain at most 64 lowercase ASCII letters, digits or hyphens. Freight timestamps require an explicit UTC or numeric offset. Delivery `startsAt` and requirements `vehicleRequirements` can be null. The published manifest maps each seed key to the internal workspace ID and fixture administrator ID.

Never add actual identities, credentials, OAuth data, invitation secrets, private data or exports from a running database. Update the versioned fixture, builder and tests together when the demo schema changes.

Offer details can contain `pickupCoordinates` with numeric `latitude` and `longitude` in degrees, or null for a pickup without coordinates. Search from Alder depot with a radius of 111.196 km to see Alder, Birch and Fern. Fern is one degree away on the equator, about 111.19508 km. Willow lies outside the radius even though its destination is Alder. The unsurveyed offer appears when the filter is cleared.
