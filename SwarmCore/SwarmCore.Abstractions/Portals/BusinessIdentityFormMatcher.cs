using System.Text.RegularExpressions;

namespace SwarmCore.Abstractions.Portals;

/// <summary>
/// Deterministic structural matcher for populating non-sensitive business profile fields on
/// onboarding/vendor forms while strictly excluding credentials, payment details, government IDs,
/// terms/consent checkboxes, and never activating Submit/Pay/Terms controls.
/// </summary>
public static class BusinessIdentityFormMatcher
{
    private static readonly HashSet<string> AllowedInputTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "", "text", "email", "tel", "url", "search"
    };

    private static readonly Regex SensitiveOrConsentPattern = new(
        @"\b("
        + @"pass(?:word|wd|code|phrase)?|pin|otp|2fa|mfa|totp|one[_\-\s]*time(?:[_\-\s]*code)?|"
        + @"verification[_\-\s]*code|security[_\-\s]*code|current[_\-\s]*password|new[_\-\s]*password|"
        + @"secret|token|auth|user[_\-\s]*name|login[_\-\s]*id|recovery|"
        + @"credit|debit|cardholder|card(?:[_\-\s]*num(?:ber)?)?|"
        + @"cc[_\-\s]*(?:name|type|given(?:[_\-\s]*name)?|family(?:[_\-\s]*name)?|num|number|exp|csc|cvc|cvv)|"
        + @"cvv|cvc|csc|expir(?:y|ation)|"
        + @"routing|iban|swift|bic|aba|bank(?:[_\-\s]*(?:account|routing|name))?|account[_\-\s]*num(?:ber)?|acct[_\-\s]*no|"
        + @"sort[_\-\s]*code|bsb|clabe|ifsc|"
        + @"ssn[0-9]*|social[_\-\s]*security|ein|tin|fein|tax[_\-\s]*(?:id|num(?:ber)?|reg(?:istration)?)|"
        + @"vat|gst|passport|driver'?s?[_\-\s]*licen[cs]e|national[_\-\s]*id|last[_\-\s]*4|"
        + @"terms|t&c|tos|agree|consent|privacy|policy|signature|sign[_\-\s]*here|acknowledge|certify|authorize|captcha|recaptcha|turnstile"
        + @")\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DbaPattern = new(
        @"\b(dba|doing[_\-\s]*business|trade[_\-\s]*name|brand[_\-\s]*name|display[_\-\s]*name|store[_\-\s]*name|public[_\-\s]*name)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex LegalNamePattern = new(
        @"\b(legal[_\-\s]*(?:business[_\-\s]*)?name|registered[_\-\s]*(?:business[_\-\s]*)?name|company[_\-\s]*name|business[_\-\s]*name|entity[_\-\s]*name|organization(?:[_\-\s]*name)?|org[_\-\s]*name|firm[_\-\s]*name)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ExplicitLine1Pattern = new(
        @"\b(address[_\-\s]*(?:line)?[_\-\s]*1|addr[_\-\s]*1|street[_\-\s]*address|street[_\-\s]*1|mailing[_\-\s]*address|billing[_\-\s]*address|business[_\-\s]*address)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex AddressLine2Pattern = new(
        @"\b(address[_\-\s]*(?:line)?[_\-\s]*2|addr[_\-\s]*2|street[_\-\s]*2|suite|apt|apartment|unit[_\-\s]*(?:no|number)?|floor|bldg|building)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex StreetAddressPattern = new(
        @"\b(street(?:[_\-\s]*address)?|address[_\-\s]*(?:line)?[_\-\s]*1|addr[_\-\s]*1|mailing[_\-\s]*address|billing[_\-\s]*address|business[_\-\s]*address|street[_\-\s]*1)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CityPattern = new(
        @"\b(city|town|locality|municipality)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex StatePattern = new(
        @"\b(state|province|region|state[_\-\s*/]*province)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PostalPattern = new(
        @"\b(zip(?:[_\-\s]*code)?|postal[_\-\s]*code|postcode|zip[_\-\s*/]*postal)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex CountryPattern = new(
        @"\b(country(?:[_\-\s]*code|[_\-\s]*name)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex WebsitePattern = new(
        @"\b(website|web[_\-\s]*site|site[_\-\s]*url|homepage|home[_\-\s]*page|company[_\-\s]*(?:url|domain)|business[_\-\s]*(?:url|domain)|url)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex BillingEmailContextPattern = new(
        @"\b(billing|invoice|invoices|accounts[_\-\s]*payable|ap[_\-\s]*email|finance|receipt)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex SupportEmailContextPattern = new(
        @"\b(support|help|customer[_\-\s]*service|service[_\-\s]*email|contact[_\-\s]*email)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex EmailPattern = new(
        @"\b(e-?mail(?:[_\-\s]*address)?)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex PhonePattern = new(
        @"\b(phone(?:[_\-\s]*num(?:ber)?)?|telephone|tel(?:[_\-\s]*no)?|business[_\-\s]*phone|billing[_\-\s]*phone|support[_\-\s]*phone|mobile)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex DescriptionPattern = new(
        @"\b(description|about(?:[_\-\s]*(?:the[_\-\s]*)?(?:business|company))?|business[_\-\s]*(?:summary|overview|bio)|company[_\-\s]*bio|summary|statement[_\-\s]*descriptor|what[_\-\s]*do[_\-\s]*you[_\-\s]*sell)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static BusinessFormFillPlan PlanFill(
        BusinessIdentityProfile profile,
        IReadOnlyList<BusinessFormInputDescriptor> inputs,
        IReadOnlyList<BusinessFormBoundaryControl>? boundaryControls = null,
        bool overwriteExisting = false)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(inputs);

        var normalized = profile.Normalized();
        var assignments = new List<BusinessFormFillAssignment>();
        var skipped = new List<BusinessFormSkippedField>();

        foreach (var input in inputs)
        {
            if (string.IsNullOrWhiteSpace(input.FieldKey))
                continue;

            if (input.IsDisabled || input.IsReadOnly)
            {
                skipped.Add(new(input.FieldKey, "Field is disabled or read-only."));
                continue;
            }

            if (!IsAllowedInputElement(input))
            {
                skipped.Add(new(input.FieldKey, $"Control type '{input.TagName}/{input.InputType}' is excluded from form-fill."));
                continue;
            }

            var combinedSignals = BuildSignals(input);
            if (SensitiveOrConsentPattern.IsMatch(combinedSignals))
            {
                skipped.Add(new(input.FieldKey, "Sensitive, credential, payment, or consent field blocked."));
                continue;
            }

            if (input.HasExistingValue && !overwriteExisting)
            {
                skipped.Add(new(input.FieldKey, "Existing field value preserved."));
                continue;
            }

            var matchedKind = ResolveFieldKind(input, combinedSignals);
            if (matchedKind is null)
            {
                skipped.Add(new(input.FieldKey, "No matching business identity field."));
                continue;
            }

            var value = ResolveValueWithFallback(normalized, matchedKind.Value);
            if (string.IsNullOrWhiteSpace(value))
            {
                skipped.Add(new(input.FieldKey, $"Profile field '{matchedKind.Value}' is empty."));
                continue;
            }

            var label = FirstNonEmpty(input.LabelText, input.AriaLabel, input.Placeholder, input.Name, input.Id, matchedKind.Value.ToString());
            assignments.Add(new BusinessFormFillAssignment(input.FieldKey, matchedKind.Value, label, value));
        }

        var boundaries = (boundaryControls ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c.Label))
            .Distinct()
            .ToArray();

        return new BusinessFormFillPlan(assignments, skipped, boundaries);
    }

    private static bool IsAllowedInputElement(BusinessFormInputDescriptor input)
    {
        if (string.Equals(input.TagName, "textarea", StringComparison.OrdinalIgnoreCase))
            return true;

        if (!string.Equals(input.TagName, "input", StringComparison.OrdinalIgnoreCase))
            return false;

        return AllowedInputTypes.Contains((input.InputType ?? "").Trim());
    }

    private static string BuildSignals(BusinessFormInputDescriptor input)
        => string.Join(' ',
            NormalizeTokenSeparators(input.Autocomplete),
            NormalizeTokenSeparators(input.Name),
            NormalizeTokenSeparators(input.Id),
            NormalizeTokenSeparators(input.LabelText),
            NormalizeTokenSeparators(input.AriaLabel),
            NormalizeTokenSeparators(input.Placeholder));

    private static string NormalizeTokenSeparators(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        var spaced = Regex.Replace(raw, "([a-z])([A-Z])", "$1 $2");
        return spaced.Replace('_', ' ').Replace('-', ' ').Replace('.', ' ');
    }

    private static BusinessIdentityFieldKind? ResolveFieldKind(BusinessFormInputDescriptor input, string signals)
    {
        var ac = (input.Autocomplete ?? "").Trim().ToLowerInvariant();
        if (ac.Contains("organization", StringComparison.Ordinal))
            return DbaPattern.IsMatch(signals) ? BusinessIdentityFieldKind.DoingBusinessAs : BusinessIdentityFieldKind.LegalName;
        if (ac.Contains("address-line2", StringComparison.Ordinal))
            return BusinessIdentityFieldKind.StreetAddressLine2;
        if (ac.Contains("address-line1", StringComparison.Ordinal) || ac.Contains("street-address", StringComparison.Ordinal))
            return BusinessIdentityFieldKind.StreetAddress;
        if (ac.Contains("address-level2", StringComparison.Ordinal))
            return BusinessIdentityFieldKind.City;
        if (ac.Contains("address-level1", StringComparison.Ordinal))
            return BusinessIdentityFieldKind.StateOrProvince;
        if (ac.Contains("postal-code", StringComparison.Ordinal))
            return BusinessIdentityFieldKind.PostalCode;
        if (ac.Contains("country", StringComparison.Ordinal))
            return BusinessIdentityFieldKind.Country;
        if (ac == "url" || string.Equals(input.InputType, "url", StringComparison.OrdinalIgnoreCase))
            return BusinessIdentityFieldKind.WebsiteUrl;
        if (ac == "email" || string.Equals(input.InputType, "email", StringComparison.OrdinalIgnoreCase))
            return ResolveEmailKind(signals);
        if (ac.StartsWith("tel", StringComparison.Ordinal) || string.Equals(input.InputType, "tel", StringComparison.OrdinalIgnoreCase))
            return BusinessIdentityFieldKind.PhoneNumber;

        // Metadata / label matching (most specific first; explicit line 1 beats mixed "(Apt / Suite)" hints)
        if (ExplicitLine1Pattern.IsMatch(signals) && !Regex.IsMatch(signals, @"\bline\s*2\b", RegexOptions.IgnoreCase))
            return BusinessIdentityFieldKind.StreetAddress;
        if (AddressLine2Pattern.IsMatch(signals))
            return BusinessIdentityFieldKind.StreetAddressLine2;
        if (StreetAddressPattern.IsMatch(signals))
            return BusinessIdentityFieldKind.StreetAddress;
        if (CityPattern.IsMatch(signals))
            return BusinessIdentityFieldKind.City;
        if (PostalPattern.IsMatch(signals))
            return BusinessIdentityFieldKind.PostalCode;
        if (StatePattern.IsMatch(signals))
            return BusinessIdentityFieldKind.StateOrProvince;
        if (CountryPattern.IsMatch(signals))
            return BusinessIdentityFieldKind.Country;
        if (DbaPattern.IsMatch(signals))
            return BusinessIdentityFieldKind.DoingBusinessAs;
        if (LegalNamePattern.IsMatch(signals))
            return BusinessIdentityFieldKind.LegalName;
        if (WebsitePattern.IsMatch(signals))
            return BusinessIdentityFieldKind.WebsiteUrl;
        if (EmailPattern.IsMatch(signals))
            return ResolveEmailKind(signals);
        if (PhonePattern.IsMatch(signals))
            return BusinessIdentityFieldKind.PhoneNumber;
        if (DescriptionPattern.IsMatch(signals) || string.Equals(input.TagName, "textarea", StringComparison.OrdinalIgnoreCase))
            return DescriptionPattern.IsMatch(signals) ? BusinessIdentityFieldKind.ShortDescription : null;

        return null;
    }

    private static BusinessIdentityFieldKind ResolveEmailKind(string signals)
    {
        if (SupportEmailContextPattern.IsMatch(signals) && !BillingEmailContextPattern.IsMatch(signals))
            return BusinessIdentityFieldKind.SupportEmail;
        return BusinessIdentityFieldKind.BillingEmail;
    }

    private static string? ResolveValueWithFallback(BusinessIdentityProfile profile, BusinessIdentityFieldKind kind)
    {
        var primary = profile.GetValue(kind);
        if (!string.IsNullOrWhiteSpace(primary))
            return primary;

        return kind switch
        {
            BusinessIdentityFieldKind.DoingBusinessAs => profile.GetValue(BusinessIdentityFieldKind.LegalName),
            BusinessIdentityFieldKind.LegalName => profile.GetValue(BusinessIdentityFieldKind.DoingBusinessAs),
            BusinessIdentityFieldKind.SupportEmail => profile.GetValue(BusinessIdentityFieldKind.BillingEmail),
            BusinessIdentityFieldKind.BillingEmail => profile.GetValue(BusinessIdentityFieldKind.SupportEmail),
            _ => null,
        };
    }

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim() ?? "";
}
