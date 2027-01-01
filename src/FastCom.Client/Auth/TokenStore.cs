using Microsoft.JSInterop;

namespace FastCom.Client.Auth;

/// <summary>
/// 🔐 تخزين الـ Token وبيانات المستخدم في <c>localStorage</c>.
/// </summary>
/// <remarks>
/// ⚠️ <b>ملاحظة أمان:</b> في Blazor WASM أي حاجة في الـ Browser ممكن تتقرا
/// من JavaScript. عشان كده <b>كل الحماية الحقيقية على الـ Server</b> —
/// الـ Token هنا مجرد إثبات هوية، والـ Server هو اللي بيتحقق منه ويقرر.
/// </remarks>
public class TokenStore
{
    private readonly IJSRuntime _js;

    public TokenStore(IJSRuntime js) => _js = js;

    private const string KToken  = "fastcom.auth.token";
    private const string KUser   = "fastcom.auth.user";
    private const string KExpire = "fastcom.auth.expires";

    /* نسخة في الذاكرة: القراءة بعد أول مرة فورية متزامنة، فلا تومض
       رسالة الصلاحية قبل وصول بيانات المستخدم من التخزين */
    private AuthUser? _cachedUser;
    private bool _cacheLoaded;

    /// <summary>بيخزّن كل حاجة بعد تسجيل دخول ناجح.</summary>
    public async Task SaveAsync(LoginResponse data, AuthUser user)
    {
        await _js.InvokeVoidAsync("fastcomStore.set", KToken,  data.Token);
        await _js.InvokeVoidAsync("fastcomStore.set", KExpire, data.ExpiresAt.ToString("o"));
        await _js.InvokeVoidAsync("fastcomStore.set", KUser,
            System.Text.Json.JsonSerializer.Serialize(user));
        _cachedUser = user; _cacheLoaded = true;
    }

    /// <summary>بيحدّث بيانات المستخدم بس (من <c>/api/auth/me</c>).</summary>
    public async Task SaveUserAsync(AuthUser user)
    {
        _cachedUser = user; _cacheLoaded = true;
        await _js.InvokeVoidAsync("fastcomStore.set", KUser,
            System.Text.Json.JsonSerializer.Serialize(user));
    }

    /// <summary>بيمسح كل حاجة (تسجيل خروج).</summary>
    public async Task ClearAsync()
    {
        _cachedUser = null; _cacheLoaded = true;
        try
        {
            await _js.InvokeVoidAsync("fastcomStore.remove", KToken);
            await _js.InvokeVoidAsync("fastcomStore.remove", KUser);
            await _js.InvokeVoidAsync("fastcomStore.remove", KExpire);
        }
        catch { /* المسح من الذاكرة تم — فشل التخزين لا يكسر الواجهة */ }
    }

    /// <summary>التوكن المخزّن — أو <c>null</c>.</summary>
    public async Task<string?> GetTokenAsync()
    {
        try { return await _js.InvokeAsync<string?>("fastcomStore.get", KToken); }
        catch { return null; }
    }

    /// <summary>بيانات المستخدم المخزّنة — أو <c>null</c>.</summary>
    public async Task<AuthUser?> GetUserAsync()
    {
        if (_cacheLoaded) return _cachedUser;
        string? json;
        try { json = await _js.InvokeAsync<string?>("fastcomStore.get", KUser); }
        catch { _cacheLoaded = true; return _cachedUser = null; }
        _cacheLoaded = true;
        if (string.IsNullOrEmpty(json)) return _cachedUser = null;

        try { return _cachedUser = System.Text.Json.JsonSerializer.Deserialize<AuthUser>(json); }
        catch { return _cachedUser = null; }
    }

    /// <summary>التوكن لسه صالح بالوقت؟</summary>
    public async Task<bool> IsNotExpiredAsync()
    {
        string? raw;
        try { raw = await _js.InvokeAsync<string?>("fastcomStore.get", KExpire); }
        catch { return true; }
        if (string.IsNullOrEmpty(raw)) return true;

        return DateTime.TryParse(raw, null,
                   System.Globalization.DateTimeStyles.RoundtripKind, out var exp)
               && exp > DateTime.UtcNow;
    }
}
