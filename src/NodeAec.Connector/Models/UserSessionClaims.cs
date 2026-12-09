using System;
using System.Text.Json.Serialization;

namespace NodeAec.Connector.Models;

/// <summary>
/// Identity and expiration claims of the user session token issued by the Node.aec
/// platform (<c>id</c>, <c>email</c>, <c>name</c>, <c>exp</c>). The master lease carries
/// no email/name — only the public id in <c>sub</c> — so the identity shown in the UI
/// must come from the user token saved in the session.
/// </summary>
public class UserSessionClaims
{
    /// <summary>Plausible unix-seconds upper bound: 01/01/2100.</summary>
    private const long MaxPlausibleUnixSeconds = 4102444800;

    /// <summary>Public user id (14 Base62 characters).</summary>
    [JsonPropertyName("id")]
    public string? Id { get; set; }

    /// <summary>Account email, shown in the account row of the Connector window.</summary>
    [JsonPropertyName("email")]
    public string? Email { get; set; }

    /// <summary>User display name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; set; }

    /// <summary>Optional JWT expiration claim (<c>exp</c>) in Unix seconds.</summary>
    [JsonPropertyName("exp")]
    public long? Exp { get; set; }

    /// <summary>
    /// Expiration instant parsed from <see cref="Exp"/>, or <c>null</c> when the token
    /// carries no <c>exp</c> claim or an out-of-range future value. Non-positive values
    /// map to Unix epoch (always in the past) without throwing.
    /// </summary>
    [JsonIgnore]
    public DateTimeOffset? ExpiresAt => Exp switch
    {
        null => null,
        <= 0 => DateTimeOffset.FromUnixTimeSeconds(0),
        >= MaxPlausibleUnixSeconds => null,
        _ => DateTimeOffset.FromUnixTimeSeconds(Exp.Value),
    };
}
