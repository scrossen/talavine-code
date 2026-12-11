namespace SwarmCore.Abstractions.Portals;

public enum BusinessIdentityFieldKind
{
    LegalName = 0,
    DoingBusinessAs = 1,
    StreetAddress = 2,
    StreetAddressLine2 = 3,
    City = 4,
    StateOrProvince = 5,
    PostalCode = 6,
    Country = 7,
    WebsiteUrl = 8,
    BillingEmail = 9,
    SupportEmail = 10,
    PhoneNumber = 11,
    ShortDescription = 12,
}

public sealed record BusinessIdentityProfile
{
    public string LegalName { get; init; } = "";
    public string DoingBusinessAs { get; init; } = "";
    public string StreetAddress { get; init; } = "";
    public string StreetAddressLine2 { get; init; } = "";
    public string City { get; init; } = "";
    public string StateOrProvince { get; init; } = "";
    public string PostalCode { get; init; } = "";
    public string Country { get; init; } = "";
    public string WebsiteUrl { get; init; } = "";
    public string BillingEmail { get; init; } = "";
    public string SupportEmail { get; init; } = "";
    public string PhoneNumber { get; init; } = "";
    public string ShortDescription { get; init; } = "";

    public int PopulatedCount()
    {
        var count = 0;
        if (!string.IsNullOrWhiteSpace(LegalName)) count++;
        if (!string.IsNullOrWhiteSpace(DoingBusinessAs)) count++;
        if (!string.IsNullOrWhiteSpace(StreetAddress)) count++;
        if (!string.IsNullOrWhiteSpace(StreetAddressLine2)) count++;
        if (!string.IsNullOrWhiteSpace(City)) count++;
        if (!string.IsNullOrWhiteSpace(StateOrProvince)) count++;
        if (!string.IsNullOrWhiteSpace(PostalCode)) count++;
        if (!string.IsNullOrWhiteSpace(Country)) count++;
        if (!string.IsNullOrWhiteSpace(WebsiteUrl)) count++;
        if (!string.IsNullOrWhiteSpace(BillingEmail)) count++;
        if (!string.IsNullOrWhiteSpace(SupportEmail)) count++;
        if (!string.IsNullOrWhiteSpace(PhoneNumber)) count++;
        if (!string.IsNullOrWhiteSpace(ShortDescription)) count++;
        return count;
    }

    public bool HasAnyValue() => PopulatedCount() > 0;

    public string? GetValue(BusinessIdentityFieldKind kind) => kind switch
    {
        BusinessIdentityFieldKind.LegalName => NullIfWhiteSpace(LegalName),
        BusinessIdentityFieldKind.DoingBusinessAs => NullIfWhiteSpace(DoingBusinessAs),
        BusinessIdentityFieldKind.StreetAddress => NullIfWhiteSpace(StreetAddress),
        BusinessIdentityFieldKind.StreetAddressLine2 => NullIfWhiteSpace(StreetAddressLine2),
        BusinessIdentityFieldKind.City => NullIfWhiteSpace(City),
        BusinessIdentityFieldKind.StateOrProvince => NullIfWhiteSpace(StateOrProvince),
        BusinessIdentityFieldKind.PostalCode => NullIfWhiteSpace(PostalCode),
        BusinessIdentityFieldKind.Country => NullIfWhiteSpace(Country),
        BusinessIdentityFieldKind.WebsiteUrl => NullIfWhiteSpace(WebsiteUrl),
        BusinessIdentityFieldKind.BillingEmail => NullIfWhiteSpace(BillingEmail),
        BusinessIdentityFieldKind.SupportEmail => NullIfWhiteSpace(SupportEmail),
        BusinessIdentityFieldKind.PhoneNumber => NullIfWhiteSpace(PhoneNumber),
        BusinessIdentityFieldKind.ShortDescription => NullIfWhiteSpace(ShortDescription),
        _ => null,
    };

    public BusinessIdentityProfile Normalized() => new()
    {
        LegalName = LegalName.Trim(),
        DoingBusinessAs = DoingBusinessAs.Trim(),
        StreetAddress = StreetAddress.Trim(),
        StreetAddressLine2 = StreetAddressLine2.Trim(),
        City = City.Trim(),
        StateOrProvince = StateOrProvince.Trim(),
        PostalCode = PostalCode.Trim(),
        Country = Country.Trim(),
        WebsiteUrl = WebsiteUrl.Trim(),
        BillingEmail = BillingEmail.Trim(),
        SupportEmail = SupportEmail.Trim(),
        PhoneNumber = PhoneNumber.Trim(),
        ShortDescription = ShortDescription.Trim(),
    };

    public override string ToString()
        => $"BusinessIdentityProfile({PopulatedCount()} populated field(s))";

    private static string? NullIfWhiteSpace(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record BusinessFormInputDescriptor(
    string FieldKey,
    string TagName,
    string InputType,
    string Name,
    string Id,
    string Autocomplete,
    string LabelText,
    string Placeholder,
    string AriaLabel,
    bool HasExistingValue,
    bool IsReadOnly,
    bool IsDisabled);

public sealed record BusinessFormBoundaryControl(
    string Kind,
    string Label);

public sealed record BusinessFormFillAssignment(
    string FieldKey,
    BusinessIdentityFieldKind FieldKind,
    string MatchedLabel,
    string Value)
{
    public override string ToString()
        => $"Assignment({FieldKey} <- {FieldKind}, <redacted>)";
}

public sealed record BusinessFormSkippedField(
    string FieldKey,
    string Reason);

public sealed record BusinessFormFillPlan(
    IReadOnlyList<BusinessFormFillAssignment> Assignments,
    IReadOnlyList<BusinessFormSkippedField> SkippedFields,
    IReadOnlyList<BusinessFormBoundaryControl> StoppedBeforeControls)
{
    public override string ToString()
        => $"BusinessFormFillPlan({Assignments.Count} assign, {SkippedFields.Count} skip, {StoppedBeforeControls.Count} boundary)";
}

public sealed record BusinessFormFilledField(
    BusinessIdentityFieldKind FieldKind,
    string MatchedLabel);

public sealed record BusinessFormFillResult(
    bool Succeeded,
    string Status,
    string Message,
    string? PageUrl,
    string? PageTitle,
    IReadOnlyList<BusinessFormFilledField> FilledFields,
    IReadOnlyList<BusinessFormSkippedField> SkippedFields,
    IReadOnlyList<BusinessFormBoundaryControl> StoppedBeforeControls,
    bool StoppedCleanlyBeforeAction = true);
