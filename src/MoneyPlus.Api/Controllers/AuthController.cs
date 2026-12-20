using System.Net.Mail;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using MoneyPlus.Api.Data;
using MoneyPlus.Api.Dtos;
using MoneyPlus.Api.Services;
using MoneyPlus.Core.Entities;

namespace MoneyPlus.Api.Controllers;

[ApiController]
[Route("api/auth")]
[EnableRateLimiting("auth")]
public class AuthController(AppDbContext db, ITokenService tokens, IEmailSender emailSender, ILogger<AuthController> logger) : ControllerBase
{
    private static readonly HashSet<string> WeakPasswords = new(StringComparer.OrdinalIgnoreCase)
    {
        "password", "password123", "password1234", "12345678", "123456789", "1234567890",
        "qwertyuiop", "admin123", "moneyplus", "moneyplus123", "letmein123"
    };

    private static (bool IsValid, string? Error) ValidatePassword(string? password)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < 10)
            return (false, "הסיסמה חייבת להכיל לפחות 10 תווים");
        if (password.Length > 128)
            return (false, "הסיסמה אינה יכולה לעלות על 128 תווים");
        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit))
            return (false, "הסיסמה חייבת לשלב אותיות ומספרים");
        if (WeakPasswords.Contains(password.Trim()))
            return (false, "הסיסמה שנבחרה פשוטה ונפוצה מדי. יש לבחור סיסמה מורכבת יותר");
        return (true, null);
    }

    private static string? NormalizeEmail(string? raw)
    {
        var e = raw?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(e)) return null;
        return MailAddress.TryCreate(e, out var m) && m.Address == e ? e : null;
    }

    private AuthResponse Issue(AppUser u)
    {
        var (token, exp) = tokens.Create(u);
        return new AuthResponse(token, exp, new AccountDto(u.Id, u.Email, u.DisplayName, u.DailyReminderTime));
    }

    [AllowAnonymous, HttpPost("register")]
    public async Task<ActionResult<AuthResponse>> Register(RegisterRequest r)
    {
        var email = NormalizeEmail(r.Email);
        if (email is null) return BadRequest("כתובת אימייל לא תקינה");
        
        var (isValidPass, passError) = ValidatePassword(r.Password);
        if (!isValidPass) return BadRequest(passError);

        if (string.IsNullOrWhiteSpace(r.DisplayName)) return BadRequest("שם תצוגה חובה");
        if (await db.AppUsers.AnyAsync(u => u.Email == email)) return Conflict("כתובת האימייל כבר רשומה");

        var user = new AppUser { Email = email, DisplayName = r.DisplayName.Trim(), PasswordHash = PasswordHasher.Hash(r.Password!) };
        db.AppUsers.Add(user);
        await db.SaveChangesAsync();

        logger.LogInformation("Security Audit: New user registration successful for {Email} from IP {IP}", email, HttpContext.Connection.RemoteIpAddress);
        return Ok(Issue(user));
    }

    [AllowAnonymous, HttpPost("login")]
    public async Task<ActionResult<AuthResponse>> Login(LoginRequest r)
    {
        var email = NormalizeEmail(r.Email);
        var user = email is null ? null : await db.AppUsers.FirstOrDefaultAsync(u => u.Email == email);
        // הודעה אחידה – לא חושפים אם האימייל קיים
        if (user is null || string.IsNullOrEmpty(r.Password) || !PasswordHasher.Verify(r.Password, user.PasswordHash))
        {
            logger.LogWarning("Security Audit: Failed login attempt for email {Email} from IP {IP}", r.Email, HttpContext.Connection.RemoteIpAddress);
            return Unauthorized("אימייל או סיסמה שגויים");
        }

        logger.LogInformation("Security Audit: Successful login for user {UserId} ({Email}) from IP {IP}", user.Id, user.Email, HttpContext.Connection.RemoteIpAddress);
        return Ok(Issue(user));
    }

    [HttpPost("logout")]
    public IActionResult Logout()
    {
        var id = User.GetUserId();
        logger.LogInformation("Security Audit: User {UserId} logged out from IP {IP}", id, HttpContext.Connection.RemoteIpAddress);
        return Ok(new { message = "ההתנתקות בוצעה בהצלחה" });
    }

    [HttpGet("me")]
    public async Task<ActionResult<AccountDto>> Me()
    {
        var id = User.GetUserId();
        var u = id is null ? null : await db.AppUsers.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id.Value);
        return u is null ? Unauthorized() : new AccountDto(u.Id, u.Email, u.DisplayName, u.DailyReminderTime);
    }

    public record UpdateProfileRequest(string DisplayName);

    [HttpPut("profile")]
    public async Task<ActionResult<AccountDto>> UpdateProfile(UpdateProfileRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.DisplayName)) return BadRequest("שם תצוגה חובה");
        var id = User.GetUserId();
        if (id is null) return Unauthorized();
        var u = await db.AppUsers.FindAsync(id.Value);
        if (u is null) return NotFound();
        u.DisplayName = r.DisplayName.Trim();
        await db.SaveChangesAsync();
        return Ok(new AccountDto(u.Id, u.Email, u.DisplayName, u.DailyReminderTime));
    }

    public record UpdateDailyReminderRequest(string? DailyReminderTime);

    /// <summary>עדכון שעת תזכורת יומית אישית למשתמש המחובר בלבד (HH:mm או null לכיבוי).</summary>
    [Authorize]
    [HttpPut("me/daily-reminder")]
    public async Task<ActionResult<AccountDto>> UpdateDailyReminder(UpdateDailyReminderRequest r)
    {
        var id = User.GetUserId();
        if (id is null) return Unauthorized();
        var u = await db.AppUsers.FindAsync(id.Value);
        if (u is null) return NotFound();

        var raw = r.DailyReminderTime?.Trim();
        if (string.IsNullOrEmpty(raw))
        {
            u.DailyReminderTime = null;
        }
        else
        {
            var parts = raw.Split(':');
            if (parts.Length != 2
                || !int.TryParse(parts[0], out var hh) || hh < 0 || hh > 23
                || !int.TryParse(parts[1], out var mm) || mm < 0 || mm > 59)
            {
                return BadRequest(new { message = "פורמט שעה לא תקין (יש להזין HH:mm)" });
            }
            u.DailyReminderTime = $"{hh:D2}:{mm:D2}";
        }

        await db.SaveChangesAsync();
        return Ok(new AccountDto(u.Id, u.Email, u.DisplayName, u.DailyReminderTime));
    }

    public record UserProjectPermissionDto(Guid ProjectId, bool IsTransactionExecutor);
    public record SystemUserDto(Guid Id, string Email, string DisplayName, DateTime CreatedAt, List<Guid> ProjectIds, List<UserProjectPermissionDto> ProjectPermissions);
    public record CreateSystemUserRequest(string DisplayName, string Email, string Password, List<Guid>? ProjectIds, List<UserProjectPermissionDto>? ProjectPermissions = null);
    public record UpdateUserRequest(string? DisplayName, string? Email);
    public record UpdateUserProjectsRequest(List<Guid>? ProjectIds, List<UserProjectPermissionDto>? ProjectPermissions = null);
    public record AdminResetPasswordRequest(string NewPassword);

    private static Dictionary<Guid, bool> BuildPermissionMap(
        List<Guid>? projectIds,
        List<UserProjectPermissionDto>? projectPermissions,
        HashSet<Guid> allowedSet)
    {
        var map = new Dictionary<Guid, bool>();
        if (projectPermissions is not null && projectPermissions.Count > 0)
        {
            foreach (var p in projectPermissions)
            {
                if (allowedSet.Contains(p.ProjectId))
                {
                    map[p.ProjectId] = p.IsTransactionExecutor;
                }
            }
            return map;
        }
        foreach (var id in projectIds ?? [])
        {
            if (allowedSet.Contains(id))
            {
                map[id] = true;
            }
        }
        return map;
    }

    /// <summary>יצירת משתמש כניסה חדש למערכת עם אימייל, סיסמה והרשאות לפרויקטים נבחרים.</summary>
    [Authorize]
    [HttpPost("users")]
    public async Task<ActionResult<SystemUserDto>> CreateSystemUser(CreateSystemUserRequest r)
    {
        var callerId = User.GetUserId();
        if (callerId is null) return Unauthorized();

        if (string.IsNullOrWhiteSpace(r.DisplayName))
            return BadRequest(new { message = "שם תצוגה חובה" });

        var email = NormalizeEmail(r.Email);
        if (email is null)
            return BadRequest(new { message = "כתובת אימייל לא תקינה" });

        var (isValidPass, passError) = ValidatePassword(r.Password);
        if (!isValidPass)
            return BadRequest(new { message = passError });

        if (await db.AppUsers.AnyAsync(u => u.Email == email))
            return Conflict(new { message = "כתובת האימייל כבר רשומה במערכת" });

        // המנהל היוצר רשאי לשייך רק פרויקטים פעילים שהוא עצמו Owner בהם
        var callerProjectIds = await db.ProjectMembers
            .AsNoTracking()
            .Where(m => m.AppUserId == callerId.Value && m.Role == MemberRole.Owner && m.Project.IsActive)
            .Select(m => m.ProjectId)
            .Distinct()
            .ToListAsync();
        if (callerProjectIds.Count == 0)
            return Forbid();
        var callerProjectSet = callerProjectIds.ToHashSet();

        var permMap = BuildPermissionMap(r.ProjectIds, r.ProjectPermissions, callerProjectSet);
        var assignedProjectIds = permMap.Keys.ToList();

        var displayName = r.DisplayName.Trim();
        var newUser = new AppUser
        {
            Email = email,
            DisplayName = displayName,
            PasswordHash = PasswordHasher.Hash(r.Password!)
        };
        db.AppUsers.Add(newUser);

        foreach (var (pid, isExec) in permMap)
        {
            db.ProjectMembers.Add(new ProjectMember
            {
                ProjectId = pid,
                AppUserId = newUser.Id,
                Role = MemberRole.Member,
                IsTransactionExecutor = isExec
            });

            if (isExec)
            {
                var firstName = displayName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? displayName;
                var hasProjectUser = await db.ProjectUsers
                    .AnyAsync(pu => pu.ProjectId == pid && (pu.Name.ToLower() == displayName.ToLower() || pu.Name.ToLower() == firstName.ToLower()));
                if (!hasProjectUser)
                {
                    db.ProjectUsers.Add(new ProjectUser
                    {
                        ProjectId = pid,
                        Name = firstName,
                        Role = "שותף/ה",
                        Avatar = "🧑"
                    });
                }
            }
        }

        await db.SaveChangesAsync();

        var permsDto = permMap.Select(kv => new UserProjectPermissionDto(kv.Key, kv.Value)).ToList();

        logger.LogWarning(
            "Security Audit: New system user {NewUserId} ({Email}) created by {CallerId} with {ProjectCount} projects",
            newUser.Id, newUser.Email, callerId, assignedProjectIds.Count);

        return Ok(new SystemUserDto(newUser.Id, newUser.Email, newUser.DisplayName, newUser.CreatedAt, assignedProjectIds, permsDto));
    }

    /// <summary>רשימת משתמשי המערכת השותפים לפרויקטים הפעילים של המשתמש המחובר.</summary>
    [Authorize]
    [HttpGet("users")]
    public async Task<ActionResult<List<SystemUserDto>>> GetUsers()
    {
        var callerId = User.GetUserId();
        if (callerId is null) return Unauthorized();

        var callerPids = await db.ProjectMembers
            .AsNoTracking()
            .Where(m => m.AppUserId == callerId.Value && m.Project.IsActive)
            .Select(m => m.ProjectId)
            .Distinct()
            .ToListAsync();

        var memberships = await db.ProjectMembers
            .AsNoTracking()
            .Where(m => callerPids.Contains(m.ProjectId) && m.Project.IsActive)
            .Select(m => new { m.AppUserId, m.ProjectId, m.IsTransactionExecutor })
            .ToListAsync();

        var visibleUserIds = memberships.Select(m => m.AppUserId).Append(callerId.Value).ToHashSet();

        var users = await db.AppUsers
            .AsNoTracking()
            .Where(u => visibleUserIds.Contains(u.Id))
            .OrderBy(u => u.CreatedAt)
            .ToListAsync();

        var permsByUser = memberships
            .GroupBy(m => m.AppUserId)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(x => x.ProjectId)
                      .Select(pg => new UserProjectPermissionDto(pg.Key, pg.First().IsTransactionExecutor))
                      .ToList());

        var result = users
            .Select(u =>
            {
                var perms = permsByUser.TryGetValue(u.Id, out var list) ? list : [];
                var pids = perms.Select(p => p.ProjectId).ToList();
                return new SystemUserDto(u.Id, u.Email, u.DisplayName, u.CreatedAt, pids, perms);
            })
            .ToList();

        return Ok(result);
    }

    private async Task<bool> IsCallerOwnerOnSharedProjectAsync(Guid callerId, Guid targetUserId)
    {
        var callerOwnerPids = await db.ProjectMembers
            .AsNoTracking()
            .Where(m => m.AppUserId == callerId && m.Role == MemberRole.Owner && m.Project.IsActive)
            .Select(m => m.ProjectId)
            .Distinct()
            .ToListAsync();
        if (callerOwnerPids.Count == 0) return false;
        return await db.ProjectMembers
            .AsNoTracking()
            .AnyAsync(m => m.AppUserId == targetUserId && callerOwnerPids.Contains(m.ProjectId));
    }

    /// <summary>עריכת פרטי משתמש מערכת (שם תצוגה, אימייל).</summary>
    [Authorize]
    [HttpPut("users/{userId:guid}")]
    public async Task<ActionResult<SystemUserDto>> UpdateUser(Guid userId, UpdateUserRequest r)
    {
        var callerId = User.GetUserId();
        if (callerId is null) return Unauthorized();
        var targetUser = await db.AppUsers.FindAsync(userId);
        if (targetUser is null) return NotFound(new { message = "משתמש לא נמצא" });

        if (callerId.Value != userId && !await IsCallerOwnerOnSharedProjectAsync(callerId.Value, userId))
            return Forbid();

        var oldDisplayName = targetUser.DisplayName;
        if (!string.IsNullOrWhiteSpace(r.DisplayName))
        {
            targetUser.DisplayName = r.DisplayName.Trim();
        }

        if (!string.IsNullOrWhiteSpace(r.Email))
        {
            var email = NormalizeEmail(r.Email);
            if (email is null) return BadRequest(new { message = "כתובת אימייל לא תקינה" });
            if (email != targetUser.Email && await db.AppUsers.AnyAsync(u => u.Email == email && u.Id != userId))
            {
                return Conflict(new { message = "כתובת האימייל כבר בשימוש על ידי משתמש אחר" });
            }
            targetUser.Email = email;
        }

        // סנכרון שם מבצע ההוצאות בפרויקטים של המשתמש אם שונה שם התצוגה (ללא פגיעה בשיוך ההיסטורי)
        if (!string.Equals(oldDisplayName, targetUser.DisplayName, StringComparison.Ordinal))
        {
            var memberPids = await db.ProjectMembers
                .AsNoTracking()
                .Where(m => m.AppUserId == targetUser.Id)
                .Select(m => m.ProjectId)
                .ToListAsync();
            if (memberPids.Count > 0)
            {
                var matchingProjectUsers = await db.ProjectUsers
                    .Where(pu => memberPids.Contains(pu.ProjectId) && pu.Name.ToLower() == oldDisplayName.ToLower())
                    .ToListAsync();
                foreach (var pu in matchingProjectUsers)
                {
                    pu.Name = targetUser.DisplayName;
                }
            }
        }

        await db.SaveChangesAsync();
        var userPerms = await db.ProjectMembers
            .AsNoTracking()
            .Where(m => m.AppUserId == targetUser.Id && m.Project.IsActive)
            .Select(m => new UserProjectPermissionDto(m.ProjectId, m.IsTransactionExecutor))
            .ToListAsync();
        var userProjectIds = userPerms.Select(p => p.ProjectId).Distinct().ToList();

        logger.LogInformation("Security Audit: User {TargetUserId} updated by {CallerId}", userId, callerId);
        return Ok(new SystemUserDto(targetUser.Id, targetUser.Email, targetUser.DisplayName, targetUser.CreatedAt, userProjectIds, userPerms));
    }

    /// <summary>עדכון רשימת הפרויקטים המורשים למשתמש מערכת כולל האם הוא מבצע עסקאות בכל פרויקט.</summary>
    [Authorize]
    [HttpPut("users/{userId:guid}/projects")]
    public async Task<ActionResult<SystemUserDto>> UpdateUserProjects(Guid userId, UpdateUserProjectsRequest r)
    {
        var callerId = User.GetUserId();
        if (callerId is null) return Unauthorized();

        var targetUser = await db.AppUsers.FindAsync(userId);
        if (targetUser is null) return NotFound(new { message = "משתמש לא נמצא" });

        // המנהל המעדכן רשאי לנהל גישה רק לפרויקטים פעילים שהוא עצמו Owner בהם (מניעת הסלמת הרשאות)
        var callerProjectIds = await db.ProjectMembers
            .AsNoTracking()
            .Where(m => m.AppUserId == callerId.Value && m.Role == MemberRole.Owner && m.Project.IsActive)
            .Select(m => m.ProjectId)
            .Distinct()
            .ToListAsync();
        if (callerProjectIds.Count == 0)
            return Forbid();
        var callerProjectSet = callerProjectIds.ToHashSet();

        var permMap = BuildPermissionMap(r.ProjectIds, r.ProjectPermissions, callerProjectSet);
        var requestedIds = permMap.Keys.ToHashSet();

        // מניעת נעילה עצמית: המשתמש המחובר חייב להישאר חבר בלפחות פרויקט פעיל אחד
        if (callerId.Value == userId && requestedIds.Count == 0 && callerProjectSet.Count > 0)
        {
            return BadRequest(new { message = "לא ניתן להסיר לעצמך את הגישה מכל הפרויקטים — חייב להישאר לפחות פרויקט אחד" });
        }

        // חברויות קיימות של המשתמש בתוך הפרויקטים שהמנהל מנהל
        var currentManagedMemberships = await db.ProjectMembers
            .Include(m => m.Project)
            .Where(m => m.AppUserId == userId && callerProjectSet.Contains(m.ProjectId))
            .ToListAsync();

        var currentManagedSet = currentManagedMemberships.Select(m => m.ProjectId).ToHashSet();
        var toRemove = currentManagedMemberships.Where(m => !requestedIds.Contains(m.ProjectId)).ToList();
        var toAddIds = requestedIds.Where(id => !currentManagedSet.Contains(id)).ToList();

        // הגנה מפני "פרויקט יתום": לא ניתן להסיר את החבר האחרון שנותר בפרויקט פעיל
        foreach (var rem in toRemove)
        {
            var otherMembersCount = await db.ProjectMembers
                .CountAsync(m => m.ProjectId == rem.ProjectId && m.AppUserId != userId);
            if (otherMembersCount == 0)
            {
                var projName = rem.Project?.Name ?? "הפרויקט";
                return BadRequest(new { message = $"לא ניתן להסיר את \"{targetUser.DisplayName}\" מהפרויקט \"{projName}\" מאחר שזהו המשתמש היחיד עם גישה אליו." });
            }
        }

        if (toRemove.Count > 0)
        {
            db.ProjectMembers.RemoveRange(toRemove);
        }

        // עדכון דגל "מבצע עסקאות" לחברויות קיימות שנשארות
        var targetFirstName = targetUser.DisplayName.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? targetUser.DisplayName.Trim();
        foreach (var existing in currentManagedMemberships.Where(m => requestedIds.Contains(m.ProjectId)))
        {
            var isExec = permMap[existing.ProjectId];
            existing.IsTransactionExecutor = isExec;
            if (isExec)
            {
                var hasProjectUser = await db.ProjectUsers
                    .AnyAsync(pu => pu.ProjectId == existing.ProjectId && (pu.Name.ToLower() == targetUser.DisplayName.ToLower() || pu.Name.ToLower() == targetFirstName.ToLower()));
                if (!hasProjectUser)
                {
                    db.ProjectUsers.Add(new ProjectUser
                    {
                        ProjectId = existing.ProjectId,
                        Name = targetFirstName,
                        Role = "שותף/ה",
                        Avatar = "🧑"
                    });
                }
            }
        }

        foreach (var addPid in toAddIds)
        {
            var isExec = permMap[addPid];
            db.ProjectMembers.Add(new ProjectMember
            {
                ProjectId = addPid,
                AppUserId = userId,
                Role = MemberRole.Member,
                IsTransactionExecutor = isExec
            });

            // יצירה אוטומטית של מבצע עסקה בפרויקט החדש אם מסומן כמבצע עסקאות (ללא פגיעה בהיסטוריה קיימת)
            if (isExec)
            {
                var hasProjectUser = await db.ProjectUsers
                    .AnyAsync(pu => pu.ProjectId == addPid && (pu.Name.ToLower() == targetUser.DisplayName.ToLower() || pu.Name.ToLower() == targetFirstName.ToLower()));
                if (!hasProjectUser)
                {
                    db.ProjectUsers.Add(new ProjectUser
                    {
                        ProjectId = addPid,
                        Name = targetFirstName,
                        Role = "שותף/ה",
                        Avatar = "🧑"
                    });
                }
            }
        }

        await db.SaveChangesAsync();

        var updatedPerms = await db.ProjectMembers
            .AsNoTracking()
            .Where(m => m.AppUserId == userId && m.Project.IsActive)
            .Select(m => new UserProjectPermissionDto(m.ProjectId, m.IsTransactionExecutor))
            .ToListAsync();
        var updatedProjectIds = updatedPerms.Select(p => p.ProjectId).Distinct().ToList();

        logger.LogWarning(
            "Security Audit: Project permissions for user {TargetUserId} ({Email}) updated by {CallerId} (+{Added} / -{Removed})",
            userId, targetUser.Email, callerId, toAddIds.Count, toRemove.Count);

        return Ok(new SystemUserDto(targetUser.Id, targetUser.Email, targetUser.DisplayName, targetUser.CreatedAt, updatedProjectIds, updatedPerms));
    }

    /// <summary>איפוס סיסמה למשתמש מערכת (מוגן תחת אימות ורושם Audit Log מלא).</summary>
    [Authorize]
    [HttpPost("users/{userId:guid}/reset-password")]
    public async Task<IActionResult> ResetPassword(Guid userId, AdminResetPasswordRequest r)
    {
        var callerId = User.GetUserId();
        if (callerId is null) return Unauthorized();
        var (isValid, passError) = ValidatePassword(r.NewPassword);
        if (!isValid) return BadRequest(new { message = passError });

        var targetUser = await db.AppUsers.FindAsync(userId);
        if (targetUser is null) return NotFound(new { message = "משתמש לא נמצא" });

        if (callerId.Value != userId && !await IsCallerOwnerOnSharedProjectAsync(callerId.Value, userId))
            return Forbid();

        targetUser.PasswordHash = PasswordHasher.Hash(r.NewPassword);
        await db.SaveChangesAsync();

        logger.LogWarning("Security Audit: Password for user {TargetUserId} ({Email}) was reset by user {CallerId} from IP {IP}",
            targetUser.Id, targetUser.Email, callerId, HttpContext.Connection.RemoteIpAddress);

        return Ok(new { message = "הסיסמה אופסה בהצלחה. כעת המשתמש יכול להתחבר עם הסיסמה החדשה." });
    }

    /// <summary>מחיקת משתמש כניסה למערכת (לא ניתן למחוק את המשתמש המחובר או את המשתמש האחרון).</summary>
    [Authorize]
    [HttpDelete("users/{userId:guid}")]
    public async Task<IActionResult> DeleteSystemUser(Guid userId)
    {
        var callerId = User.GetUserId();
        if (callerId is null) return Unauthorized();
        if (callerId == userId)
            return BadRequest(new { message = "לא ניתן למחוק את המשתמש המחובר כעת למערכת" });

        var targetUser = await db.AppUsers.FindAsync(userId);
        if (targetUser is null) return NotFound(new { message = "משתמש לא נמצא" });

        if (!await IsCallerOwnerOnSharedProjectAsync(callerId.Value, userId))
            return Forbid();

        var totalUsers = await db.AppUsers.CountAsync();
        if (totalUsers <= 1)
            return BadRequest(new { message = "לא ניתן למחוק את משתמש הכניסה האחרון במערכת" });

        var memberships = await db.ProjectMembers.Where(m => m.AppUserId == userId).ToListAsync();
        if (memberships.Count > 0)
            db.ProjectMembers.RemoveRange(memberships);

        db.AppUsers.Remove(targetUser);
        await db.SaveChangesAsync();

        logger.LogWarning("Security Audit: System user {TargetUserId} ({Email}) deleted by user {CallerId} from IP {IP}",
            targetUser.Id, targetUser.Email, callerId, HttpContext.Connection.RemoteIpAddress);

        return Ok(new { message = $"משתמש הכניסה \"{targetUser.DisplayName}\" נמחק בהצלחה" });
    }

    public record ForgotPasswordRequest(string Email);
    public record ResetPasswordByCodeRequest(string Email, string Code, string NewPassword);

    /// <summary>שליחת קוד איפוס סיסמה למייל מתוך מסך ההתחברות.</summary>
    [AllowAnonymous, HttpPost("forgot-password")]
    public async Task<IActionResult> ForgotPassword(ForgotPasswordRequest r, CancellationToken ct)
    {
        var email = NormalizeEmail(r.Email);
        if (email is null) return BadRequest(new { message = "כתובת אימייל לא תקינה" });

        var user = await db.AppUsers.FirstOrDefaultAsync(u => u.Email == email, ct);
        bool emailSent = false;
        if (user is not null)
        {
            var code = RandomNumberGenerator.GetInt32(100000, 1_000_000).ToString();
            user.PasswordResetCodeHash = PasswordHasher.Hash(code);
            user.PasswordResetExpiresAtUtc = DateTime.UtcNow.AddMinutes(15);
            await db.SaveChangesAsync(ct);

            try
            {
                emailSent = await emailSender.SendPasswordResetCodeAsync(user.Email, user.DisplayName, code, ct);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed sending password reset email to {Email}", user.Email);
                return StatusCode(502, new { message = "שליחת מייל האיפוס נכשלה. בדוק את הגדרות שרת הדואר (SMTP)." });
            }
        }

        if (!emailSender.IsConfigured)
        {
            return Ok(new
            {
                message = "קוד איפוס נוצר, אך שרת שליחת המייל (SMTP) אינו מוגדר עדיין בסביבה.",
                emailConfigured = false,
                emailSent = false
            });
        }

        return Ok(new
        {
            message = "אם כתובת האימייל רשומה במערכת, נשלח אליה מייל עם קוד איפוס סיסמה.",
            emailConfigured = true,
            emailSent
        });
    }

    /// <summary>אימות קוד האיפוס וקביעת סיסמה חדשה ממסך ההתחברות.</summary>
    [AllowAnonymous, HttpPost("reset-password-by-code")]
    public async Task<ActionResult<AuthResponse>> ResetPasswordByCode(ResetPasswordByCodeRequest r, CancellationToken ct)
    {
        var email = NormalizeEmail(r.Email);
        if (email is null) return BadRequest(new { message = "כתובת אימייל לא תקינה" });

        var (isValidPass, passError) = ValidatePassword(r.NewPassword);
        if (!isValidPass) return BadRequest(new { message = passError });

        var code = r.Code?.Trim() ?? "";
        var user = await db.AppUsers.FirstOrDefaultAsync(u => u.Email == email, ct);
        if (user is null
            || string.IsNullOrWhiteSpace(user.PasswordResetCodeHash)
            || user.PasswordResetExpiresAtUtc is null
            || user.PasswordResetExpiresAtUtc < DateTime.UtcNow
            || !PasswordHasher.Verify(code, user.PasswordResetCodeHash))
        {
            return BadRequest(new { message = "קוד האיפוס שגוי או שפג תוקפו" });
        }

        user.PasswordHash = PasswordHasher.Hash(r.NewPassword);
        user.PasswordResetCodeHash = null;
        user.PasswordResetExpiresAtUtc = null;
        await db.SaveChangesAsync(ct);

        logger.LogWarning("Security Audit: Password reset completed via email code for {Email} from IP {IP}", email, HttpContext.Connection.RemoteIpAddress);
        return Ok(Issue(user));
    }
}
