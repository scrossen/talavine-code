using SwarmCore.Abstractions.Ontology;

namespace SwarmCore.Abstractions.Crm;

/// <summary>Response for <c>GET api/crm/ontology/types</c>.</summary>
public sealed record CrmOntologyTypesResponse(IReadOnlyList<ObjectTypeSchema> Types);

/// <summary>Response for <c>GET api/crm/ontology/object</c>.</summary>
public sealed record CrmOntologyObjectResponse(
    ObjectView ObjectView,
    ObjectTypeSchema? Schema,
    IReadOnlyList<ObjectActionAvailability> Actions);

/// <summary>Request body for <c>POST api/crm/ontology/resolve-client</c>.</summary>
public sealed record CrmClientResolveRequest(
    string? Email = null,
    string? Phone = null,
    int MaxLinkedRecords = 10);

/// <summary>Exact resolved CRM client record plus visible linked CRM objects.</summary>
public sealed record CrmClientResolveMatch(
    ObjectView Contact,
    IReadOnlyList<ObjectView> LinkedObjects);

/// <summary>
/// Response for exact <c>ClientIdentity</c> resolution across Desktop and CRM.
/// <see cref="Status"/> is <c>"Resolved"</c>, <c>"Ambiguous"</c>, or <c>"NotFound"</c>.
/// </summary>
public sealed record CrmClientResolveResponse(
    string Status,
    string? Message = null,
    CrmClientResolveMatch? Match = null,
    IReadOnlyList<ObjectRef>? AmbiguousContacts = null);
