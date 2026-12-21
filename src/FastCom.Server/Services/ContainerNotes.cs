namespace FastCom.Server.Services;

/// <summary>
/// ‏#108 — أرقام الحاويات اليدوية: تُخزَّن داخل عمود <c>Notes</c> القائم نفسه
/// (بلا أي تغيير في قاعدة البيانات) ككتلة ختامية: سطر عنوانه بالضبط
/// «أرقام الحاويات:» يتبعه رقم حاوية واحد في كل سطر حتى نهاية النص.
///
/// <para>
/// ‏#109 — ملاحظات **فاتورة المورد** قد تحمل كتلة ختامية ثانية بعد كتلة
/// الحاويات مباشرة: ختم التحويل لفاتورة عميل — سطر عنوانه بالضبط
/// «حُوّلت إلى فاتورة عميل:» يتبعه سطر برقم فاتورة العميل ثم سطر
/// «بتاريخ yyyy-MM-dd». الترتيب ثابت: الحاويات أولًا ثم الختم، وكل كتلة
/// تُفصل وتُدمج مستقلة مع حفظ الأخرى كما هي.
/// </para>
///
/// <para>
/// الفصل والدمج يحدثان هنا فقط على الخادم — العميل يستلم الملاحظات نظيفة
/// والحاويات والختم في حقول مستقلة، ولا يرى الكتل الخام أبدًا داخل الملاحظات.
/// </para>
///
/// <para>
/// 🔴 ملاحظات بلا أي سطر عنوان تمر كما هي حرفيًا (دخولًا وخروجًا) — لا قصّ ولا تعديل.
/// </para>
/// </summary>
public static class ContainerNotes
{
    /// <summary>سطر العنوان الذي يفتتح كتلة الحاويات داخل الملاحظات.</summary>
    public const string Marker = "أرقام الحاويات:";

    /// <summary>‏#109 — سطر العنوان الذي يفتتح كتلة ختم التحويل داخل ملاحظات فاتورة المورد.</summary>
    public const string StampMarker = "حُوّلت إلى فاتورة عميل:";

    /// <summary>سطر العنوان الذي يفتتح كتلة بيانات التحويل داخل ملاحظات فاتورة العميل
    /// المحوّلة من فاتورة مورد: العميل النهائي ورقم البوكينج والتوكيل الملاحي،
    /// نصًا حرًا كما كتبه المستخدم ليظهر في الطباعة كما هو.</summary>
    public const string InfoMarker = "بيانات التحويل:";
    public const string EndCustomerLabel = "العميل النهائي:";
    public const string BookingNumberLabel = "رقم البوكينج:";
    public const string ShippingAgentLabel = "التوكيل الملاحي:";

    /// <summary>حد عمود الملاحظات في القاعدة (StringLength 1000).</summary>
    public const int MaxLength = 1000;

    /// <summary>‏#109 — ختم تحويل فاتورة مورد إلى فاتورة عميل (رقم الفاتورة + تاريخ التحويل).</summary>
    public record ConversionStamp(string InvoiceNumber, string Date);

    /// <summary>بيانات التحويل اليدوية على فاتورة العميل المحوّلة (نص حر، كلها اختيارية).</summary>
    public record ConversionInfo(string? EndCustomer, string? BookingNumber, string? ShippingAgent)
    {
        public bool IsEmpty => string.IsNullOrWhiteSpace(EndCustomer)
                            && string.IsNullOrWhiteSpace(BookingNumber)
                            && string.IsNullOrWhiteSpace(ShippingAgent);
    }

    /// <summary>نتيجة الفصل الكامل: ملاحظات نظيفة + نص الحاويات + ختم التحويل + بيانات التحويل.</summary>
    public record Parts(string? CleanNotes, string? ContainersText, ConversionStamp? Stamp,
        ConversionInfo? Info = null);

    /// <summary>
    /// يفصل الملاحظات المخزّنة إلى (ملاحظات نظيفة، نص الحاويات).
    /// بلا سطر عنوان: الملاحظات تعود كما هي دون أي تغيير والحاويات <c>null</c>.
    /// </summary>
    public static (string? CleanNotes, string? ContainersText) Extract(string? notes)
    {
        var p = ExtractAll(notes);
        return (p.CleanNotes, p.ContainersText);
    }

    /// <summary>
    /// ‏#109 — الفصل الكامل: (ملاحظات نظيفة، نص الحاويات، ختم التحويل).
    /// الكتلتان ختاميتان بأي ترتيب وُجدتا؛ كل كتلة تُقرأ حتى بداية الكتلة
    /// التالية أو نهاية النص. بلا أي عنوان: الملاحظات تعود كما هي حرفيًا.
    /// </summary>
    public static Parts ExtractAll(string? notes)
    {
        if (string.IsNullOrEmpty(notes)) return new Parts(notes, null, null);

        var lines = notes.Split('\n');

        var markers = new[] { Marker, StampMarker, InfoMarker };
        var idxOf = new Dictionary<string, int>();
        for (var idx = 0; idx < lines.Length; idx++)
        {
            var t = lines[idx].Trim();
            foreach (var m in markers)
                if (t == m && !idxOf.ContainsKey(m)) idxOf[m] = idx;
        }

        if (idxOf.Count == 0) return new Parts(notes, null, null);

        var firstBlock = idxOf.Values.Min();
        var clean = string.Join("\n", lines.Take(firstBlock)).TrimEnd();

        string? BlockContent(string marker)
        {
            if (!idxOf.TryGetValue(marker, out var markerIdx)) return null;
            var end = idxOf.Values.Where(v => v > markerIdx)
                        .DefaultIfEmpty(lines.Length).Min();
            var text = string.Join("\n", lines.Skip(markerIdx + 1).Take(end - markerIdx - 1)).Trim();
            return text.Length == 0 ? null : text;
        }

        var containers = BlockContent(Marker);

        ConversionStamp? stamp = null;
        var stampText = BlockContent(StampMarker);
        if (stampText is not null)
        {
            var sLines = stampText.Split('\n')
                .Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
            if (sLines.Count > 0)
            {
                var date = sLines.Count > 1 && sLines[1].StartsWith("بتاريخ ")
                    ? sLines[1]["بتاريخ ".Length..].Trim()
                    : "";
                stamp = new ConversionStamp(sLines[0], date);
            }
        }

        ConversionInfo? info = null;
        var infoText = BlockContent(InfoMarker);
        if (infoText is not null)
        {
            string? endCustomer = null, bookingNumber = null, shippingAgent = null;
            foreach (var raw in infoText.Split('\n'))
            {
                var line = raw.Trim();
                if (line.StartsWith(EndCustomerLabel))
                    endCustomer = NullIfEmpty(line[EndCustomerLabel.Length..]);
                else if (line.StartsWith(BookingNumberLabel))
                    bookingNumber = NullIfEmpty(line[BookingNumberLabel.Length..]);
                else if (line.StartsWith(ShippingAgentLabel))
                    shippingAgent = NullIfEmpty(line[ShippingAgentLabel.Length..]);
            }
            var parsed = new ConversionInfo(endCustomer, bookingNumber, shippingAgent);
            if (!parsed.IsEmpty) info = parsed;
        }

        return new Parts(clean.Length == 0 ? null : clean, containers, stamp, info);
    }

    private static string? NullIfEmpty(string value)
    {
        var t = value.Trim();
        return t.Length == 0 ? null : t;
    }

    /// <summary>قيمة نص حر في سطر واحد: الأسطر الداخلية تصير مسافة حتى لا تكسر الكتلة.</summary>
    private static string? OneLine(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var t = string.Join(" ", value.Split(new[] { '\n', '\r' },
            StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim())
            .Where(x => x.Length > 0));
        return t.Length == 0 ? null : t;
    }

    /// <summary>
    /// يدمج الملاحظات النظيفة ونص الحاويات في نص واحد جاهز للتخزين.
    /// نص الحاويات يُطبَّع أولًا (تقسيم على الأسطر والفواصل، قصّ كل رقم،
    /// إسقاط الفراغات، وإعادة وصل بسطر لكل رقم). إن خلا من أي رقم يعود
    /// نص الملاحظات كما هو (و<c>null</c> إن خلا الاثنان).
    /// 🔴 على المستدعي رفض الحفظ إن تجاوز الناتج <see cref="MaxLength"/>.
    /// </summary>
    public static string? Compose(string? cleanNotes, string? containersText) =>
        Compose(cleanNotes, containersText, null);

    /// <summary>
    /// ‏#109 — الدمج الكامل لملاحظات فاتورة المورد: ملاحظات نظيفة + كتلة
    /// الحاويات + كتلة ختم التحويل (بهذا الترتيب الثابت). تمرير ختم
    /// <c>null</c> يحذف كتلة الختم؛ وتمرير نص حاويات خالٍ يحذف كتلة الحاويات.
    /// </summary>
    public static string? Compose(string? cleanNotes, string? containersText,
        ConversionStamp? stamp) =>
        Compose(cleanNotes, containersText, stamp, null);

    /// <summary>
    /// الدمج الكامل مع بيانات التحويل اليدوية (فاتورة عميل محوّلة): ملاحظات
    /// نظيفة + كتلة الحاويات + كتلة بيانات التحويل + كتلة الختم، بهذا الترتيب.
    /// بيانات خالية تحذف كتلتها؛ وكل قيمة تُحفظ سطرًا واحدًا كما كُتبت.
    /// </summary>
    public static string? Compose(string? cleanNotes, string? containersText,
        ConversionStamp? stamp, ConversionInfo? info)
    {
        var result = (string?)null;

        var numbers = SplitNumbers(containersText);
        var clean = string.IsNullOrWhiteSpace(cleanNotes) ? null : cleanNotes.TrimEnd();
        result = clean;

        if (numbers.Count > 0)
        {
            var block = Marker + "\n" + string.Join("\n", numbers);
            result = result is null ? block : result + "\n" + block;
        }

        if (info is not null && !info.IsEmpty)
        {
            var infoLines = new List<string> { InfoMarker };
            if (OneLine(info.EndCustomer) is { } ec) infoLines.Add(EndCustomerLabel + " " + ec);
            if (OneLine(info.BookingNumber) is { } bn) infoLines.Add(BookingNumberLabel + " " + bn);
            if (OneLine(info.ShippingAgent) is { } sa) infoLines.Add(ShippingAgentLabel + " " + sa);
            if (infoLines.Count > 1)
            {
                var block = string.Join("\n", infoLines);
                result = result is null ? block : result + "\n" + block;
            }
        }

        if (stamp is not null && !string.IsNullOrWhiteSpace(stamp.InvoiceNumber))
        {
            var block = StampMarker + "\n" + stamp.InvoiceNumber.Trim()
                        + "\n" + "بتاريخ " + stamp.Date;
            result = result is null ? block : result + "\n" + block;
        }

        return result;
    }

    /// <summary>يحوّل نص حاويات حر (أسطر و/أو فواصل) إلى قائمة أرقام نظيفة.</summary>
    public static List<string> SplitNumbers(string? containersText)
    {
        if (string.IsNullOrWhiteSpace(containersText)) return new List<string>();

        return containersText
            .Split(new[] { '\n', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(x => x.Trim())
            .Where(x => x.Length > 0)
            .ToList();
    }
}
