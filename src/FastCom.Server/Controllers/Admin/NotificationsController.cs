using System.Security.Claims;
using FastCom.Domain.Entities;
using FastCom.Infrastructure.Persistence;
using FastCom.Server.Auth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace FastCom.Server.Controllers.Admin;

/// <summary>
/// الإشعارات — <c>UserId = NULL</c> معناه إشعام عام لكل المستخدمين.
/// <para>مافيش <c>NOTIFICATION.VIEW</c> في الـ schema — فالقراءة متاحة لأي مستخدم مسجّل
/// (بيشوف بتاعه + العام)، والإنشاء والحذف بصلاحية <c>NOTIFICATION.MANAGE</c>.</para>
/// </summary>
[ApiController]
[Route("api/notifications")]
[Authorize]
public class NotificationsController : ControllerBase
{
    private static readonly string[] Priorities = { "Low", "Normal", "High", "Critical" };

    private readonly FastComDbContext _db;
    private readonly IPermissionService _perms;

    public NotificationsController(FastComDbContext db, IPermissionService perms)
    { _db = db; _perms = perms; }

    private int CurrentUserId() =>
        int.TryParse(User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : -1;

    private static string? B(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    // ═══════════════ DTOs ═══════════════

    public record Item(long NotificationId, string NotificationType, string Title, string Message,
        string? EntityType, long? EntityId, string Priority, bool IsRead, DateTime CreatedAt,
        DateTime? ReadAt, bool IsGlobal);

    public record CreateRequest(string? NotificationType, string? Title, string? Message,
        string? Priority, int? UserId, string? EntityType, long? EntityId);

    // ═══════════════ LIST ═══════════════

    /* الإشعار العام الذي قرأه المستخدم له نسخة شخصية مقروءة؛ الأصل العام
       يجب أن يُحجب عنه وإلا ظهر مكررًا وبقي عدّاد غير المقروء مرتفعًا
       بينما الصفحة تعرضه مقروءًا. المطابقة بمحتوى الإشعار وكیانه. */
    private static string KeyOf(string type, string title, string message, string? entityType, long? entityId)
        => string.Join("\u001f", type, title, message, entityType ?? "", entityId?.ToString() ?? "");

    private async Task<HashSet<string>> ReadCopyKeysAsync(int uid, CancellationToken ct)
    {
        var copies = await _db.Notifications.AsNoTracking()
            .Where(n => n.UserId == uid && n.IsRead)
            .Select(n => new { n.NotificationType, n.Title, n.Message, n.EntityType, n.EntityId })
            .ToListAsync(ct);
        return copies.Select(c => KeyOf(c.NotificationType, c.Title, c.Message, c.EntityType, c.EntityId))
                     .ToHashSet();
    }

    [HttpGet]
    public async Task<IActionResult> List(bool unreadOnly = false, int take = 100,
        CancellationToken ct = default)
    {
        if (take <= 0 || take > 500) take = 100;
        var uid = CurrentUserId();
        var readKeys = await ReadCopyKeysAsync(uid, ct);

        var all = await _db.Notifications.AsNoTracking()
            .Where(n => n.UserId == uid || n.UserId == null)
            .OrderByDescending(n => n.CreatedAt)
            .Select(n => new Item(n.NotificationId, n.NotificationType, n.Title, n.Message,
                n.EntityType, n.EntityId, n.Priority, n.IsRead, n.CreatedAt, n.ReadAt,
                n.UserId == null))
            .ToListAsync(ct);

        var rows = all
            .Where(n => !(n.IsGlobal && !n.IsRead &&
                          readKeys.Contains(KeyOf(n.NotificationType, n.Title, n.Message, n.EntityType, n.EntityId))))
            .Where(n => !unreadOnly || !n.IsRead)
            .Take(take)
            .ToList();

        return Ok(rows);
    }

    /// <summary>عدد اللي لسه مااتقراش — للجرس في الـ Header.</summary>
    [HttpGet("unread-count")]
    public async Task<IActionResult> UnreadCount(CancellationToken ct)
    {
        var uid = CurrentUserId();
        var readKeys = await ReadCopyKeysAsync(uid, ct);

        var unread = await _db.Notifications.AsNoTracking()
            .Where(x => (x.UserId == uid || x.UserId == null) && !x.IsRead)
            .Select(x => new { x.UserId, x.NotificationType, x.Title, x.Message, x.EntityType, x.EntityId })
            .ToListAsync(ct);

        /* نفس قاعدة القائمة حرفيًا: الشارة = غير المقروء في الصفحة */
        var n = unread.Count(x => !(x.UserId == null &&
            readKeys.Contains(KeyOf(x.NotificationType, x.Title, x.Message, x.EntityType, x.EntityId))));
        return Ok(new { count = n });
    }

    // ═══════════════ تعليم كمقروء ═══════════════

    [HttpPost("{id:long}/read")]
    public async Task<IActionResult> Read(long id, CancellationToken ct)
    {
        var uid = CurrentUserId();
        var n = await _db.Notifications
            .FirstOrDefaultAsync(x => x.NotificationId == id &&
                                      (x.UserId == uid || x.UserId == null), ct);
        if (n is null) return NotFound(new { message = "الإشعار غير موجود" });
        if (n.IsRead) return Ok(new { message = "مقروء من قبل" });

        // الإشعار العام بيتعلّم مقروء للمستخدم ده بنسخة خاصة — عشان مايتخفيش عن الباقين
        if (n.UserId is null)
        {
            _db.Notifications.Add(new Notification
            {
                UserId           = uid,
                BranchId         = n.BranchId,
                NotificationType = n.NotificationType,
                Title            = n.Title,
                Message          = n.Message,
                EntityType       = n.EntityType,
                EntityId         = n.EntityId,
                Priority         = n.Priority,
                IsRead           = true,
                ReadAt           = DateTime.UtcNow
            });
            await _db.SaveChangesAsync(ct);
            return Ok(new { message = "تم تعليمه كمقروء" });
        }

        n.IsRead = true;
        n.ReadAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        return Ok(new { message = "تم تعليمه كمقروء" });
    }

    [HttpPost("read-all")]
    public async Task<IActionResult> ReadAll(CancellationToken ct)
    {
        var uid = CurrentUserId();

        var mine = await _db.Notifications
            .Where(n => n.UserId == uid && !n.IsRead).ToListAsync(ct);
        foreach (var n in mine) { n.IsRead = true; n.ReadAt = DateTime.UtcNow; }

        // العام — نسخ مقروءة لهذا المستخدم، دون تكرار ما سبق نسخه
        var readKeys = await ReadCopyKeysAsync(uid, ct);
        var globals = (await _db.Notifications.AsNoTracking()
            .Where(n => n.UserId == null && !n.IsRead).ToListAsync(ct))
            .Where(g => !readKeys.Contains(
                KeyOf(g.NotificationType, g.Title, g.Message, g.EntityType, g.EntityId)))
            .ToList();
        foreach (var g in globals)
        {
            _db.Notifications.Add(new Notification
            {
                UserId           = uid,
                BranchId         = g.BranchId,
                NotificationType = g.NotificationType,
                Title            = g.Title,
                Message          = g.Message,
                EntityType       = g.EntityType,
                EntityId         = g.EntityId,
                Priority         = g.Priority,
                IsRead           = true,
                ReadAt           = DateTime.UtcNow
            });
        }

        await _db.SaveChangesAsync(ct);
        return Ok(new { message = $"تم تعليم {mine.Count + globals.Count} إشعار كمقروء" });
    }

    // ═══════════════ إنشاء ═══════════════

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateRequest req, CancellationToken ct)
    {
        if (!await _perms.HasAsync(CurrentUserId(), "NOTIFICATION.MANAGE", ct))
            return Forbid();
        if (req is null) return BadRequest(new { message = "البيانات غير مكتملة" });
        if (string.IsNullOrWhiteSpace(req.Title)) return BadRequest(new { message = "العنوان مطلوب" });
        if (string.IsNullOrWhiteSpace(req.Message)) return BadRequest(new { message = "نص الإشعار مطلوب" });
        if (req.Title.Length > 200) return BadRequest(new { message = "العنوان أطول من 200 حرف" });
        if (req.Message.Length > 1000) return BadRequest(new { message = "النص أطول من 1000 حرف" });

        var priority = string.IsNullOrWhiteSpace(req.Priority) ? "Normal" : req.Priority.Trim();
        if (!Priorities.Contains(priority))
            return BadRequest(new { message = "قيمة الأولوية غير صحيحة" });

        if (req.UserId is not null &&
            !await _db.Users.AnyAsync(u => u.Id == req.UserId, ct))
            return BadRequest(new { message = "المستخدم غير موجود — اتركه فارغًا ليكون الإشعار عامًا" });

        _db.Notifications.Add(new Notification
        {
            UserId           = req.UserId,
            BranchId         = int.TryParse(User.FindFirstValue("branchId"), out var b) && b > 0 ? b : null,
            NotificationType = B(req.NotificationType) ?? "General",
            Title            = req.Title.Trim(),
            Message          = req.Message.Trim(),
            EntityType       = B(req.EntityType),
            EntityId         = req.EntityId,
            Priority         = priority,
            IsRead           = false
        });
        await _db.SaveChangesAsync(ct);

        return Ok(new { message = req.UserId is null ? "تم إرسال الإشعار إلى جميع المستخدمين" : "تم إرسال الإشعار" });
    }

    // ═══════════════ حذف ═══════════════

    [HttpDelete("{id:long}")]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        var uid = CurrentUserId();
        var n = await _db.Notifications.FirstOrDefaultAsync(x => x.NotificationId == id, ct);
        if (n is null) return NotFound(new { message = "الإشعار غير موجود" });

        // بتاعه هو — يحذفه. غير كده لازم صلاحية الإدارة.
        if (n.UserId != uid && !await _perms.HasAsync(uid, "NOTIFICATION.MANAGE", ct))
            return Forbid();

        _db.Notifications.Remove(n);
        await _db.SaveChangesAsync(ct);

        return Ok(new { message = "تم حذف الإشعار" });
    }
}
