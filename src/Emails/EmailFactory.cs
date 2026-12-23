using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Zipper.Emails;

internal static class EmailFactory
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly EmailData Data = LoadEmailData();

    private static readonly string[] EmailDomains = Data.EmailDomains;
    private static readonly string[] Departments = Data.Departments;
    private static readonly string[] Places = Data.Places;
    private static readonly string[] Venues = Data.Venues;
    private static readonly string[] Websites = Data.Websites;
    private static readonly string[] Services = Data.Services;

    private static readonly Dictionary<EmailCategory, List<EmailTemplateBase>> TemplatesByCategory =
        Data.Templates.ToDictionary(
            kvp => Enum.Parse<EmailCategory>(kvp.Key, ignoreCase: true),
            kvp => kvp.Value);

    // Aliases into Data.Templates; treat as read-only — mutating would corrupt the shared data.
    private static readonly List<EmailTemplateBase> BusinessTemplates = TemplatesByCategory[EmailCategory.Business];
    private static readonly List<EmailTemplateBase> TechnicalTemplates = TemplatesByCategory[EmailCategory.Technical];
    private static readonly List<EmailTemplateBase> SupportTemplates = TemplatesByCategory[EmailCategory.Support];
    private static readonly List<EmailTemplateBase> PersonalTemplates = TemplatesByCategory[EmailCategory.Personal];
    private static readonly List<EmailTemplateBase> MarketingTemplates = TemplatesByCategory[EmailCategory.Marketing];
    private static readonly List<EmailTemplateBase> LegalTemplates = TemplatesByCategory[EmailCategory.Legal];
    private static readonly List<EmailTemplateBase> FinancialTemplates = TemplatesByCategory[EmailCategory.Financial];
    private static readonly List<EmailTemplateBase> NotificationTemplates = TemplatesByCategory[EmailCategory.Notification];
    private static readonly List<EmailTemplateBase> HealthcareTemplates = TemplatesByCategory[EmailCategory.Healthcare];
    private static readonly List<EmailTemplateBase> EducationTemplates = TemplatesByCategory[EmailCategory.Education];
    private static readonly List<EmailTemplateBase> EcommerceTemplates = TemplatesByCategory[EmailCategory.Ecommerce];
    private static readonly List<EmailTemplateBase> TravelTemplates = TemplatesByCategory[EmailCategory.Travel];

    /// <summary>
    /// Fixed reference clock for seeded email generation. Template placeholders
    /// such as <c>{meeting}</c> embed hours and minutes, so two <see cref="DateTime.UtcNow"/>
    /// captures on either side of a minute boundary would disagree.
    /// </summary>
    internal static readonly DateTime SeededReferenceDate = new(2024, 1, 15, 12, 0, 0, DateTimeKind.Utc);

    internal static Email Create(FileWorkItem item, FileGenerationRequest request, Random seeded)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(seeded);

        Email email;
        if (!request.Metadata.WithThreading)
        {
            var referenceDate = request.Metadata.Seed.HasValue
                ? SeededReferenceDate
                : DateTime.UtcNow;
            email = Create((int)item.Index, (int)item.Index, category: null, seeded, referenceDate);
        }
        else
        {
            var plan = EmailThreadPlan.GetOrCreate(request);
            var node = plan.GetNode(item.Index);
            email = Create(node);
        }

        var realism = request.Metadata.GetMimeRealismOptions();
        if (realism.IsEnabled)
        {
            email = ApplyRealism(email, realism, seeded);
        }

        if (request.Metadata.TimeZoneSpread)
        {
            email = TimeZoneSpread.Apply(
                email,
                request.Metadata.Seed.GetValueOrDefault(),
                item.Index);
        }

        return email;
    }

    private static readonly string[] NonAsciiPhrases = new[]
    {
        " — Projektprüfung",
        " — Résumé & Café",
        " — Confirmación y año",
        " — 報告書確認",
        " — Отчет о проекте",
    };

    private static Email ApplyRealism(Email email, MimeRealismOptions realism, Random seeded)
    {
        var subject = email.Subject;
        if (realism.EncodedWords && !Rfc2047Helper.ContainsNonAscii(subject) && seeded.Next(2) == 0)
        {
            var phrase = NonAsciiPhrases[seeded.Next(NonAsciiPhrases.Length)];
            subject += phrase;
        }

        string? htmlBody = email.HtmlBody;
        if (realism.MultipartAlternative && string.IsNullOrEmpty(htmlBody))
        {
            htmlBody = $"<html><body><p>{System.Net.WebUtility.HtmlEncode(email.Body).Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "<br/>\n", StringComparison.Ordinal)}</p></body></html>";
        }

        return email with
        {
            Subject = subject,
            HtmlBody = htmlBody,
        };
    }

    internal static Email Create(EmailThreadNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        return new Email
        {
            To = GenerateEmailAddress(node.RecipientIndex, "recipient"),
            From = GenerateEmailAddress(node.SenderIndex, "sender"),
            Subject = node.Subject,
            Body = node.Body,
            SentDate = node.SentDate,
            Cc = node.Cc,
            IsHighPriority = node.IsHighPriority,
            RequestReadReceipt = node.RequestReadReceipt,
            ReplyTo = node.ReplyTo,
            MessageId = node.MessageId,
            InReplyTo = node.InReplyTo,
            References = node.References,
            ThreadId = node.ThreadDocId,
            IsInclusive = node.IsInclusive,
            ThreadParentId = node.ThreadParentDocId,
        };
    }

    internal static Email Create(int recipientIndex, int senderIndex, EmailCategory? category, Random random)
    {
        return Create(recipientIndex, senderIndex, category, random, DateTime.UtcNow);
    }

    internal static Email Create(int recipientIndex, int senderIndex, EmailCategory? category, Random random, DateTime referenceDate)
    {
        ArgumentNullException.ThrowIfNull(random);
        var selectedCategory = category ?? GetRandomCategory(random);
        var templates = GetTemplatesForCategory(selectedCategory);
        var baseTemplate = templates[random.Next(templates.Count)];
        return new Email
        {
            To = GenerateEmailAddress(recipientIndex, "recipient"),
            From = GenerateEmailAddress(senderIndex, "sender"),
            Subject = GenerateSubject(baseTemplate.Subject, recipientIndex, senderIndex, random, referenceDate),
            Body = GenerateBody(baseTemplate.Body, recipientIndex, senderIndex, random, referenceDate),
            SentDate = GenerateSentDate(selectedCategory, random, referenceDate),
            Cc = GenerateCcAddresses(selectedCategory, recipientIndex, random),
            IsHighPriority = ShouldBeHighPriority(selectedCategory, random),
            RequestReadReceipt = ShouldRequestReadReceipt(selectedCategory, random),
            ReplyTo = GenerateReplyToAddress(senderIndex, selectedCategory, random),
        };
    }

    internal static Email CreateContextual(EmailContext context, Random random)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(random);
        var referenceDate = context.SentDate ?? DateTime.UtcNow;
        var baseTemplate = GetContextualBaseTemplate(context);
        return new Email
        {
            To = GenerateEmailAddress(context.RecipientIndex, context.RecipientType ?? "recipient"),
            From = GenerateEmailAddress(context.SenderIndex, context.SenderType ?? "sender"),
            Subject = GenerateSubject(baseTemplate.Subject, context.RecipientIndex, context.SenderIndex, random, referenceDate),
            Body = GenerateBody(baseTemplate.Body, context.RecipientIndex, context.SenderIndex, random, referenceDate),
            SentDate = context.SentDate ?? GenerateSentDate(context.Category, random, referenceDate),
            Cc = GenerateCcAddresses(context.Category, context.RecipientIndex, random),
            IsHighPriority = context.IsHighPriority ?? ShouldBeHighPriority(context.Category, random),
            RequestReadReceipt = context.RequestReadReceipt ?? ShouldRequestReadReceipt(context.Category, random),
            ReplyTo = GenerateReplyToAddress(context.SenderIndex, context.Category, random),
        };
    }

    internal static string GenerateEmailAddress(int index, string type)
    {
        ArgumentNullException.ThrowIfNull(type);

        // Validate index - must be non-negative
        if (index < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(index), "Index must be non-negative.");
        }

        var domain = EmailDomains[index % EmailDomains.Length];
        if (ReferenceEquals(type, "recipient") || ReferenceEquals(type, "sender"))
        {
            return $"{type}{index:D3}@{domain}";
        }

        // Validate type - must be a valid email local-part component
        // Reject characters that are invalid in email addresses or could cause header injection
        if (type.Length == 0)
        {
            throw new ArgumentException("Type cannot be empty.", nameof(type));
        }

        foreach (char c in type)
        {
            if (c < 32 || c > 126) // Control characters
            {
                throw new ArgumentException($"Type contains invalid character U+{(int)c:X4}.", nameof(type));
            }
            // Reject characters that are special in email addresses or headers
            if ("()<>@,;:\\\"[]".Contains(c, StringComparison.Ordinal))
            {
                throw new ArgumentException($"Type contains invalid character '{c}'.", nameof(type));
            }
        }

        return $"{type.ToLowerInvariant()}{index:D3}@{domain}";
    }

    internal static string GetDomainForIndex(int index) => EmailDomains[index % EmailDomains.Length];

    // Keep in sync with BuildReplacements() random draws below (called twice per Email: Subject + Body).
    private const int BuildReplacementsDrawCount = 27;

    internal static int GetTemplatesCountForCategory(EmailCategory category) => GetTemplatesForCategory(category).Count;

    /// <summary>
    /// Advances <paramref name="random"/> by the exact number of draws consumed by
    /// <see cref="Create(int, int, EmailCategory?, Random, DateTime)"/> so Loadfile-Only
    /// attachment planning stays aligned with EML generation.
    /// </summary>
    internal static void SimulateEmailRandomConsumption(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);

        // 1. GetRandomCategory
        var selectedCategory = GetRandomCategory(random);

        // 2. template selection
        var templateCount = GetTemplatesCountForCategory(selectedCategory);
        _ = random.Next(templateCount);

        // 3 & 4. BuildReplacements (called twice: once for Subject, once for Body)
        for (int i = 0; i < BuildReplacementsDrawCount * 2; i++)
        {
            _ = random.Next();
        }

        // 5. GenerateSentDate
        _ = random.Next(); // baseDaysAgo
        _ = random.Next(); // AddHours
        _ = random.Next(); // AddMinutes

        // 6. GenerateCcAddresses
        if (random.NextDouble() <= GetCcProbability(selectedCategory))
        {
            _ = random.Next(1, 4);
        }

        // 7. ShouldBeHighPriority
        _ = random.NextDouble();

        // 8. ShouldRequestReadReceipt
        _ = random.NextDouble();

        // 9. GenerateReplyToAddress
        _ = random.NextDouble();
    }

    private static readonly EmailCategory[] AllCategories = Enum.GetValues<EmailCategory>();

    internal static EmailCategory GetRandomCategory(Random random)
    {
        return AllCategories[random.Next(AllCategories.Length)];
    }

    internal static List<EmailTemplateBase> GetTemplatesForCategory(EmailCategory category)
    {
        return category switch
        {
            EmailCategory.Business => BusinessTemplates,
            EmailCategory.Personal => PersonalTemplates,
            EmailCategory.Technical => TechnicalTemplates,
            EmailCategory.Marketing => MarketingTemplates,
            EmailCategory.Legal => LegalTemplates,
            EmailCategory.Financial => FinancialTemplates,
            EmailCategory.Notification => NotificationTemplates,
            EmailCategory.Support => SupportTemplates,
            EmailCategory.Healthcare => HealthcareTemplates,
            EmailCategory.Education => EducationTemplates,
            EmailCategory.Ecommerce => EcommerceTemplates,
            EmailCategory.Travel => TravelTemplates,
            _ => BusinessTemplates,
        };
    }

    private static EmailTemplateBase GetContextualBaseTemplate(EmailContext context)
    {
        var templates = GetTemplatesForCategory(context.Category);
        return templates[context.TemplateIndex % templates.Count];
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
    private readonly struct ReplacementDraws
    {
        public readonly int DateDays;
        public readonly int Quarter;
        public readonly int DepartmentIdx;
        public readonly int Amount;
        public readonly int DeadlineDays;
        public readonly int MeetingDays;
        public readonly int PlaceIdx;
        public readonly int VenueIdx;
        public readonly int WebsiteIdx;
        public readonly int ServiceIdx;
        public readonly int Reset1;
        public readonly int Reset2;
        public readonly int Growth;
        public readonly int Payment;
        public readonly int Account;
        public readonly int StartHour;
        public readonly int StartAmPm;
        public readonly int EndHour;
        public readonly int EndAmPm;
        public readonly int MonthsAgo;
        public readonly int GpaDigit;
        public readonly int CoursesCompleted;
        public readonly int Attendance;
        public readonly int Credits;
        public readonly int SeatNum;
        public readonly int SeatLetter;
        public readonly int RentalPeriod;

        public ReplacementDraws(Random random)
        {
            // Keep exact draw order in sync with BuildReplacementsDrawCount (27 draws).
            this.DateDays = random.Next(1, 30);
            this.Quarter = random.Next(1, 5);
            this.DepartmentIdx = random.Next(Departments.Length);
            this.Amount = random.Next(100, 50000);
            this.DeadlineDays = random.Next(1, 90);
            this.MeetingDays = random.Next(1, 14);
            this.PlaceIdx = random.Next(Places.Length);
            this.VenueIdx = random.Next(Venues.Length);
            this.WebsiteIdx = random.Next(Websites.Length);
            this.ServiceIdx = random.Next(Services.Length);
            this.Reset1 = random.Next();
            this.Reset2 = random.Next();
            this.Growth = random.Next(5, 25);
            this.Payment = random.Next(25, 500);
            this.Account = random.Next(100000, 999999);
            this.StartHour = random.Next(0, 12);
            this.StartAmPm = random.Next(0, 2);
            this.EndHour = random.Next(13, 23);
            this.EndAmPm = random.Next(0, 2);
            this.MonthsAgo = random.Next(0, 12);
            this.GpaDigit = random.Next(4, 9);
            this.CoursesCompleted = random.Next(3, 6);
            this.Attendance = random.Next(85, 100);
            this.Credits = random.Next(9, 18);
            this.SeatNum = random.Next(1, 30);
            this.SeatLetter = random.Next(0, 6);
            this.RentalPeriod = random.Next(1, 14);
        }
    }

    private static bool TryResolvePlaceholder(
        ReadOnlySpan<char> key,
        int recipientIndex,
        int senderIndex,
        in ReplacementDraws d,
        DateTime referenceDate,
        out string value)
    {
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        value = key switch
        {
            "{recipient}" => $"Recipient {recipientIndex:D3}",
            "{sender}" => $"Sender {senderIndex:D3}",
            "{case}" => $"CASE{recipientIndex:D6}",
            "{invoice}" => $"INV{recipientIndex:D6}",
            "{ticket}" => $"TKT{recipientIndex:D6}",
            "{date}" => referenceDate.AddDays(-d.DateDays).ToString("MMM dd, yyyy", inv),
            "{course}" => $"Course {(recipientIndex % 100) + 1}",
            "{project}" => $"Project {(recipientIndex % 50) + 1}",
            "{quarter}" => $"Q{d.Quarter}",
            "{company}" => $"Company {(senderIndex % 100) + 1}",
            "{department}" => Departments[d.DepartmentIdx],
            "{amount}" => $"${d.Amount:N2}",
            "{deadline}" => referenceDate.AddDays(d.DeadlineDays).ToString("MMM dd, yyyy", inv),
            "{meeting}" => referenceDate.AddDays(d.MeetingDays).ToString("MMM dd, yyyy 'at' HH:mm", inv),
            "{place}" => Places[d.PlaceIdx],
            "{venue}" => Venues[d.VenueIdx],
            "{website}" => Websites[d.WebsiteIdx],
            "{service}" => Services[d.ServiceIdx],
            "{reset_link}" => $"https://example.com/reset?token={d.Reset1:x8}{d.Reset2:x8}",
            "{growth}" => $"{d.Growth}",
            "{payment}" => $"{d.Payment:N2}",
            "{account}" => $"ACC{d.Account:D6}",
            "{start_time}" => $"{d.StartHour:D2}:00 {(d.StartAmPm == 0 ? "AM" : "PM")}",
            "{end_time}" => $"{d.EndHour:D2}:00 {(d.EndAmPm == 0 ? "PM" : "AM")}",
            "{month}" => referenceDate.AddMonths(-d.MonthsAgo).ToString("MMMM", inv),
            "{gpa}" => $"3.{d.GpaDigit}",
            "{courses_completed}" => $"{d.CoursesCompleted}",
            "{attendance}" => $"{d.Attendance}",
            "{credits}" => $"{d.Credits}",
            "{gate}" => $"A{(senderIndex % 20) + 1}",
            "{seat}" => $"{d.SeatNum}{(char)('A' + d.SeatLetter)}",
            "{rental_period}" => $"{d.RentalPeriod}",
            "{description}" => "User account lockout after multiple attempts.",
            "{solution}" => "Reset password and cleared lockout flag.",
            "{priority}" => (recipientIndex % 3) == 0 ? "High" : "Normal",
            _ => null!,
        };
        return value is not null;
    }

    private static string ApplyReplacements(string template, int recipientIndex, int senderIndex, Random random, DateTime referenceDate)
    {
        var draws = new ReplacementDraws(random);
        if (string.IsNullOrEmpty(template))
        {
            return template;
        }

        int openBraceIndex = template.IndexOf('{', StringComparison.Ordinal);
        if (openBraceIndex == -1)
        {
            return template;
        }

        StringBuilder? sb = null;
        int currentIndex = 0;

        while (openBraceIndex != -1)
        {
            int closeBraceIndex = template.IndexOf('}', openBraceIndex + 1);
            if (closeBraceIndex == -1)
            {
                break;
            }

            int length = closeBraceIndex - openBraceIndex + 1;
            var keySpan = template.AsSpan(openBraceIndex, length);

            if (TryResolvePlaceholder(keySpan, recipientIndex, senderIndex, in draws, referenceDate, out var value))
            {
                if (sb is null)
                {
                    sb = new StringBuilder(template.Length * 2);
                    sb.Append(template, 0, openBraceIndex);
                }
                else
                {
                    sb.Append(template, currentIndex, openBraceIndex - currentIndex);
                }
                sb.Append(value);
                currentIndex = closeBraceIndex + 1;
                openBraceIndex = template.IndexOf('{', currentIndex);
            }
            else
            {
                openBraceIndex = template.IndexOf('{', openBraceIndex + 1);
            }
        }

        if (sb is null)
        {
            return template;
        }

        if (currentIndex < template.Length)
        {
            sb.Append(template, currentIndex, template.Length - currentIndex);
        }

        return sb.ToString();
    }

    internal static string GenerateSubject(string baseSubject, int recipientIndex, int senderIndex, Random random, DateTime referenceDate)
    {
        return ApplyReplacements(baseSubject, recipientIndex, senderIndex, random, referenceDate);
    }

    internal static string GenerateBody(string baseBody, int recipientIndex, int senderIndex, Random random, DateTime referenceDate)
    {
        return ApplyReplacements(baseBody, recipientIndex, senderIndex, random, referenceDate);
    }

    internal static DateTime GenerateSentDate(EmailCategory category, Random random, DateTime referenceDate)
    {
        var baseDaysAgo = category switch
        {
            EmailCategory.Notification => random.Next(1, 7),
            EmailCategory.Personal => random.Next(1, 30),
            EmailCategory.Business => random.Next(1, 60),
            EmailCategory.Technical => random.Next(1, 45),
            EmailCategory.Marketing => random.Next(1, 90),
            EmailCategory.Legal => random.Next(1, 180),
            EmailCategory.Financial => random.Next(1, 45),
            EmailCategory.Support => random.Next(1, 14),
            EmailCategory.Healthcare => random.Next(1, 90),
            EmailCategory.Education => random.Next(1, 120),
            EmailCategory.Ecommerce => random.Next(1, 60),
            EmailCategory.Travel => random.Next(1, 365),
            _ => random.Next(1, 30),
        };

        return referenceDate.AddDays(-baseDaysAgo).AddHours(random.Next(-23, 24)).AddMinutes(random.Next(-59, 60));
    }

    internal static string? GenerateCcAddresses(EmailCategory category, int recipientIndex, Random random)
    {
        if (random.NextDouble() > GetCcProbability(category))
        {
            return null;
        }

        var ccCount = random.Next(1, 4);
        var ccAddresses = new List<string>();
        for (int i = 0; i < ccCount; i++)
        {
            ccAddresses.Add(GenerateEmailAddress(recipientIndex + i + 1, "cc"));
        }

        return string.Join(", ", ccAddresses);
    }

    internal static bool ShouldBeHighPriority(EmailCategory category, Random random)
    {
        return category switch
        {
            EmailCategory.Legal => random.NextDouble() > 0.7,
            EmailCategory.Financial => random.NextDouble() > 0.8,
            EmailCategory.Support => random.NextDouble() > 0.9,
            EmailCategory.Technical => random.NextDouble() > 0.85,
            _ => random.NextDouble() > 0.95,
        };
    }

    internal static bool ShouldRequestReadReceipt(EmailCategory category, Random random)
    {
        return category switch
        {
            EmailCategory.Legal => random.NextDouble() > 0.3,
            EmailCategory.Financial => random.NextDouble() > 0.4,
            EmailCategory.Business => random.NextDouble() > 0.7,
            _ => random.NextDouble() > 0.9,
        };
    }

    internal static string? GenerateReplyToAddress(int senderIndex, EmailCategory category, Random random)
    {
        if (random.NextDouble() > GetReplyToProbability(category))
        {
            return null;
        }

        return GenerateEmailAddress(senderIndex, "reply");
    }

    private static double GetCcProbability(EmailCategory category)
    {
        return category switch
        {
            EmailCategory.Business => 0.6,
            EmailCategory.Technical => 0.4,
            EmailCategory.Legal => 0.5,
            EmailCategory.Financial => 0.4,
            EmailCategory.Support => 0.3,
            EmailCategory.Marketing => 0.8,
            EmailCategory.Healthcare => 0.3,
            EmailCategory.Education => 0.5,
            EmailCategory.Ecommerce => 0.2,
            EmailCategory.Travel => 0.4,
            _ => 0.2,
        };
    }

    private static double GetReplyToProbability(EmailCategory category)
    {
        return category switch
        {
            EmailCategory.Support => 0.7,
            EmailCategory.Marketing => 0.8,
            EmailCategory.Business => 0.3,
            EmailCategory.Technical => 0.4,
            EmailCategory.Healthcare => 0.2,
            EmailCategory.Education => 0.4,
            EmailCategory.Ecommerce => 0.6,
            EmailCategory.Travel => 0.3,
            _ => 0.1,
        };
    }


    internal sealed record EmailTemplateBase(string Subject, string Body);

    internal sealed record EmailData(
        string[] EmailDomains,
        string[] Departments,
        string[] Places,
        string[] Venues,
        string[] Websites,
        string[] Services,
        Dictionary<string, List<EmailTemplateBase>> Templates);

    private static EmailData LoadEmailData()
    {
        var assembly = Assembly.GetExecutingAssembly();
        const string resourceName = "Zipper.Emails.email-templates.json";
        using var stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded resource '{resourceName}' not found.");
        using var reader = new StreamReader(stream);
        var json = reader.ReadToEnd();
        return JsonSerializer.Deserialize<EmailData>(json, JsonOpts)
            ?? throw new InvalidOperationException($"Failed to deserialize '{resourceName}'.");
    }
}
