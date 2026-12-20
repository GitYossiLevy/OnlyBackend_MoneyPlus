using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using MoneyPlus.Api.Data;
using MoneyPlus.Api.Dtos;
using MoneyPlus.Api.Services;
using MoneyPlus.Core.Entities;

namespace MoneyPlus.Api.Controllers;

[ApiController]
[Route("api/projects")]
public class ProjectsController(AppDbContext db, ILogger<ProjectsController> logger) : ControllerBase
{
    public record ProjectDto(Guid Id, string Name, string DefaultCurrency, int CycleStartDay, List<string> PaymentMethods, string? DailyReminderTime, string ProjectType = "התנהלות חודשית", List<string>? InactivePaymentMethods = null, string PlanningBasis = "smart", string? DefaultPaymentMethod = null, string? MyDefaultPaymentMethod = null);
    public record CreateProjectRequest(string Name, string? DefaultCurrency, int? CycleStartDay, List<string>? PaymentMethods, string? DailyReminderTime, string? ProjectType, List<string>? InactivePaymentMethods = null, string? PlanningBasis = null);

    private static string NormalizePlanningBasis(string? basis) => basis?.Trim() switch
    {
        "avg3m" => "avg3m",
        "currentPlanned" => "currentPlanned",
        "currentActual" => "currentActual",
        _ => "smart"
    };

    private static ProjectDto ToProjectDto(Project p, string? myDefaultPaymentMethod = null) => new(
        p.Id,
        p.Name,
        p.DefaultCurrency,
        p.CycleStartDay,
        p.GetPaymentMethods(),
        p.DailyReminderTime,
        string.IsNullOrWhiteSpace(p.ProjectType) ? "התנהלות חודשית" : p.ProjectType,
        p.GetInactivePaymentMethods(),
        NormalizePlanningBasis(p.PlanningBasis),
        string.IsNullOrWhiteSpace(p.DefaultPaymentMethod) ? null : p.DefaultPaymentMethod.Trim(),
        string.IsNullOrWhiteSpace(myDefaultPaymentMethod) ? null : myDefaultPaymentMethod.Trim()
    );

    [HttpGet]
    public async Task<List<ProjectDto>> Get()
    {
        var uid = User.GetUserId();
        var items = await db.ProjectMembers.AsNoTracking().Where(m => m.AppUserId == uid && m.Project.IsActive)
            .OrderBy(m => m.Project.CreatedAt)
            .Select(m => new { m.Project, m.DefaultPaymentMethod })
            .ToListAsync();

        return items.Select(x => ToProjectDto(x.Project, x.DefaultPaymentMethod)).ToList();
    }

    [HttpGet("{projectId:guid}")]
    public async Task<ActionResult<ProjectDto>> GetById(Guid projectId)
    {
        var uid = User.GetUserId();
        var p = await db.Projects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == projectId && x.IsActive);
        if (p is null) return NotFound();
        string? myDefault = null;
        if (uid.HasValue)
        {
            myDefault = await db.ProjectMembers.AsNoTracking()
                .Where(m => m.ProjectId == projectId && m.AppUserId == uid.Value)
                .Select(m => m.DefaultPaymentMethod)
                .FirstOrDefaultAsync();
        }
        return Ok(ToProjectDto(p, myDefault));
    }

    [HttpPost]
    public async Task<ActionResult<ProjectDto>> Create(CreateProjectRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return BadRequest("שם פרויקט חובה");
        var uid = User.GetUserId();
        if (uid is null) return Unauthorized();
        var p = new Project
        {
            Name = r.Name.Trim(),
            ProjectType = string.IsNullOrWhiteSpace(r.ProjectType) ? "התנהלות חודשית" : r.ProjectType.Trim(),
            DefaultCurrency = r.DefaultCurrency ?? "ILS",
            CycleStartDay = Math.Clamp(r.CycleStartDay ?? 10, 1, 28),
            DailyReminderTime = r.DailyReminderTime ?? "20:30"
        };
        if (r.PaymentMethods is not null && r.PaymentMethods.Count > 0)
        {
            p.SetPaymentMethods(r.PaymentMethods);
        }
        else
        {
            // ירושה אוטומטית של כרטיסי האשראי (💳) מפרויקטים קיימים של המשתמש כדי שבכל הפרויקטים יהיו כרטיסי האשראי
            var existingMemberProjects = await db.ProjectMembers.AsNoTracking()
                .Where(m => m.AppUserId == uid.Value && m.Project.IsActive)
                .Select(m => m.Project)
                .ToListAsync();
            var sharedCards = existingMemberProjects
                .SelectMany(ep => ep.GetPaymentMethods())
                .Where(m => m.StartsWith("💳") || m.Contains("ויזה") || m.Contains("ישראכרט") || m.Contains("מאסטרקארד") || m.Contains("כאל") || m.Contains("מקס"))
                .Distinct()
                .ToList();
            if (sharedCards.Count > 0)
            {
                p.SetPaymentMethods(p.GetPaymentMethods().Concat(sharedCards));
            }
        }

        // כל פרויקט חדש מתחיל עם קטגוריות הכנסה בסיסיות ומשתמשי הבית
        p.IncomeCategories =
        [
            new() { ProjectId = p.Id, Name = "שכר עבודה", Icon = "💼" },
            new() { ProjectId = p.Id, Name = "קצבאות וסיוע", Icon = "🏛️" },
            new() { ProjectId = p.Id, Name = "מתנות ואחר", Icon = "🎁" }
        ];
        p.Users =
        [
            new() { ProjectId = p.Id, Name = "יוסי", Role = "מנהל ראשי 👑", Avatar = "👨‍💼", IsActiveDefault = true },
            new() { ProjectId = p.Id, Name = "ענבר", Role = "שותפה 🤝", Avatar = "👩‍💼", IsActiveDefault = false }
        ];
        db.Projects.Add(p);
        db.ProjectMembers.Add(new ProjectMember { ProjectId = p.Id, AppUserId = uid.Value, Role = MemberRole.Owner });
        await db.SaveChangesAsync();
        return CreatedAtAction(nameof(Get), ToProjectDto(p));
    }

    public record UpdateProjectRequest(string? Name, string? DefaultCurrency, int? CycleStartDay, List<string>? PaymentMethods, string? DailyReminderTime, string? ProjectType, List<string>? InactivePaymentMethods = null, string? PlanningBasis = null, string? DefaultPaymentMethod = null, bool ClearDefaultPaymentMethod = false);

    [HttpPut("{projectId:guid}")]
    public async Task<ActionResult<ProjectDto>> Update(Guid projectId, [FromBody] UpdateProjectRequest r)
    {
        var p = await db.Projects.FirstOrDefaultAsync(x => x.Id == projectId);
        if (p is null) return NotFound();
        if (!string.IsNullOrWhiteSpace(r.Name)) p.Name = r.Name.Trim();
        if (!string.IsNullOrWhiteSpace(r.ProjectType)) p.ProjectType = r.ProjectType.Trim();
        if (!string.IsNullOrWhiteSpace(r.DefaultCurrency)) p.DefaultCurrency = r.DefaultCurrency.Trim();
        if (r.CycleStartDay.HasValue) p.CycleStartDay = Math.Clamp(r.CycleStartDay.Value, 1, 28);
        if (!string.IsNullOrWhiteSpace(r.PlanningBasis)) p.PlanningBasis = NormalizePlanningBasis(r.PlanningBasis);
        if (r.ClearDefaultPaymentMethod)
            p.DefaultPaymentMethod = null;
        else if (r.DefaultPaymentMethod is not null)
            p.DefaultPaymentMethod = string.IsNullOrWhiteSpace(r.DefaultPaymentMethod) ? null : r.DefaultPaymentMethod.Trim();
        if (r.PaymentMethods is not null)
        {
            var oldMethods = p.GetPaymentMethods();
            var systemMethods = oldMethods.Where(m => m == "עסקת תשלומים" || m == "Installments" || m.Contains("תשלומים")).ToList();
            var candidateMethods = r.PaymentMethods.Union(systemMethods).ToList();

            var removedMethods = oldMethods
                .Where(m => m != "עסקת תשלומים" && m != "Installments" && !m.Contains("תשלומים"))
                .Except(candidateMethods)
                .ToList();

            if (removedMethods.Count > 0)
            {
                var txLabels = await db.Transactions
                    .Where(t => t.ProjectId == projectId && !string.IsNullOrEmpty(t.PaymentMethodLabel))
                    .Select(t => t.PaymentMethodLabel!)
                    .Distinct()
                    .ToListAsync();

                foreach (var rm in removedMethods)
                {
                    var rmClean = System.Text.RegularExpressions.Regex.Replace(rm, @"^[\p{Cs}\p{So}\p{Sk}\p{Sm}\s]+", "").Trim();
                    if (txLabels.Any(l => l.Equals(rm, StringComparison.OrdinalIgnoreCase) ||
                                          System.Text.RegularExpressions.Regex.Replace(l, @"^[\p{Cs}\p{So}\p{Sk}\p{Sm}\s]+", "").Trim().Equals(rmClean, StringComparison.OrdinalIgnoreCase)))
                    {
                        return BadRequest($"לא ניתן למחוק את אמצעי התשלום \"{rm}\" מכיוון שקיימות תנועות המשויכות אליו. ניתן לשנות את שמו בלבד.");
                    }
                }
            }
            p.SetPaymentMethods(candidateMethods);
        }
        if (r.InactivePaymentMethods is not null)
        {
            p.SetInactivePaymentMethods(r.InactivePaymentMethods);
        }
        if (r.DailyReminderTime is not null) p.DailyReminderTime = string.IsNullOrWhiteSpace(r.DailyReminderTime) ? null : r.DailyReminderTime.Trim();
        await db.SaveChangesAsync();
        return Ok(ToProjectDto(p));
    }

    [HttpGet("{projectId:guid}/payment-methods/in-use")]
    public async Task<ActionResult<List<string>>> GetInUsePaymentMethods(Guid projectId)
    {
        var labels = await db.Transactions
            .Where(t => t.ProjectId == projectId)
            .Select(t => !string.IsNullOrEmpty(t.PaymentMethodLabel) ? t.PaymentMethodLabel : t.PaymentMethod.ToString())
            .Distinct()
            .ToListAsync();
        return Ok(labels);
    }

    [HttpDelete("{projectId:guid}")]
    [RequireProjectOwner]
    public async Task<IActionResult> Delete(Guid projectId)
    {
        var p = await db.Projects.FirstOrDefaultAsync(x => x.Id == projectId);
        if (p is null) return NotFound();
        p.IsActive = false;
        await db.SaveChangesAsync();
        logger.LogWarning("Security Audit: Project {ProjectId} deactivated (deleted) by user {UserId}", projectId, User.GetUserId());
        return NoContent();
    }

    [HttpPost("{projectId:guid}/payment-methods/rename")]
    public async Task<ActionResult<ProjectDto>> RenamePaymentMethod(Guid projectId, [FromBody] RenamePaymentMethodRequest req)
    {
        var p = await db.Projects.FirstOrDefaultAsync(x => x.Id == projectId);
        if (p is null) return NotFound("פרויקט לא נמצא");

        var oldClean = req.OldName.Trim();
        var newClean = req.NewName.Trim();
        if (string.IsNullOrWhiteSpace(oldClean) || string.IsNullOrWhiteSpace(newClean))
            return BadRequest("שמות אמצעי התשלום לא יכולים להיות ריקים");

        var methods = p.GetPaymentMethods();
        var oldNameNoEmoji = System.Text.RegularExpressions.Regex.Replace(oldClean, @"^[\p{Cs}\p{So}\p{Sk}\p{Sm}\s]+", "").Trim();
        
        var index = methods.FindIndex(m => 
            m.Equals(oldClean, StringComparison.OrdinalIgnoreCase) || 
            System.Text.RegularExpressions.Regex.Replace(m, @"^[\p{Cs}\p{So}\p{Sk}\p{Sm}\s]+", "").Trim().Equals(oldNameNoEmoji, StringComparison.OrdinalIgnoreCase));
        
        if (index >= 0)
        {
            methods[index] = newClean;
        }
        else
        {
            methods.Add(newClean);
        }
        p.SetPaymentMethods(methods);

        var txs = await db.Transactions.Where(t => t.ProjectId == projectId).ToListAsync();
        foreach (var t in txs)
        {
            var tLabelNoEmoji = t.PaymentMethodLabel != null 
                ? System.Text.RegularExpressions.Regex.Replace(t.PaymentMethodLabel, @"^[\p{Cs}\p{So}\p{Sk}\p{Sm}\s]+", "").Trim() 
                : "";

            if (string.Equals(t.PaymentMethodLabel, oldClean, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(tLabelNoEmoji) && string.Equals(tLabelNoEmoji, oldNameNoEmoji, StringComparison.OrdinalIgnoreCase)) ||
                (string.IsNullOrEmpty(t.PaymentMethodLabel) && string.Equals(t.PaymentMethod.ToString(), oldNameNoEmoji, StringComparison.OrdinalIgnoreCase)))
            {
                t.PaymentMethodLabel = newClean;
            }
        }

        var inactives = p.GetInactivePaymentMethods();
        var inactIdx = inactives.FindIndex(m =>
            m.Equals(oldClean, StringComparison.OrdinalIgnoreCase) ||
            System.Text.RegularExpressions.Regex.Replace(m, @"^[\p{Cs}\p{So}\p{Sk}\p{Sm}\s]+", "").Trim().Equals(oldNameNoEmoji, StringComparison.OrdinalIgnoreCase));
        if (inactIdx >= 0)
        {
            inactives[inactIdx] = newClean;
            p.SetInactivePaymentMethods(inactives);
        }

        await db.SaveChangesAsync();
        var callerUid = User.GetUserId();
        string? callerDefaultPm = null;
        if (callerUid.HasValue)
        {
            callerDefaultPm = await db.ProjectMembers.AsNoTracking()
                .Where(m => m.ProjectId == projectId && m.AppUserId == callerUid.Value)
                .Select(m => m.DefaultPaymentMethod)
                .FirstOrDefaultAsync();
        }
        return Ok(ToProjectDto(p, callerDefaultPm));
    }

    public record UpdateMyDefaultPaymentMethodRequest(string? DefaultPaymentMethod);

    /// <summary>עדכון אמצעי תשלום ברירת מחדל אישי למשתמש המחובר בפרויקט זה.</summary>
    [HttpPut("{projectId:guid}/my-default-payment-method")]
    public async Task<ActionResult<ProjectDto>> UpdateMyDefaultPaymentMethod(Guid projectId, [FromBody] UpdateMyDefaultPaymentMethodRequest r)
    {
        var uid = User.GetUserId();
        if (uid is null) return Unauthorized();
        var member = await db.ProjectMembers
            .Include(m => m.Project)
            .FirstOrDefaultAsync(m => m.ProjectId == projectId && m.AppUserId == uid.Value);
        if (member is null || member.Project is null) return NotFound();

        member.DefaultPaymentMethod = string.IsNullOrWhiteSpace(r.DefaultPaymentMethod) ? null : r.DefaultPaymentMethod.Trim();
        await db.SaveChangesAsync();
        return Ok(ToProjectDto(member.Project, member.DefaultPaymentMethod));
    }

    public record AssignPaymentMethodProjectsRequest(string MethodName, List<Guid> ActiveProjectIds, string? PreviousMethodName = null);

    private static string StripMethodEmoji(string raw) =>
        System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"^[\p{Cs}\p{So}\p{Sk}\p{Sm}\s]+", "").Trim();

    private static bool IsSameMethodLabel(string a, string b)
    {
        var ac = a.Trim();
        var bc = b.Trim();
        if (ac.Equals(bc, StringComparison.OrdinalIgnoreCase)) return true;
        var aNo = StripMethodEmoji(ac);
        var bNo = StripMethodEmoji(bc);
        return !string.IsNullOrEmpty(aNo) && aNo.Equals(bNo, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>שיוך כרטיס אשראי / אמצעי תשלום לפרויקטים נבחרים בפעולה אחת (כולל ארכוב בטוח בפרויקטים עם היסטוריה).</summary>
    [HttpPut("payment-methods/assign")]
    public async Task<ActionResult<List<ProjectDto>>> AssignPaymentMethodToProjects([FromBody] AssignPaymentMethodProjectsRequest req)
    {
        var uid = User.GetUserId();
        if (uid is null) return Unauthorized();

        var methodClean = req.MethodName?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(methodClean))
            return BadRequest("שם אמצעי תשלום חובה");

        var memberProjectIds = await db.ProjectMembers
            .AsNoTracking()
            .Where(m => m.AppUserId == uid.Value && m.Project.IsActive)
            .Select(m => m.ProjectId)
            .Distinct()
            .ToListAsync();

        var activeSet = (req.ActiveProjectIds ?? [])
            .Where(id => memberProjectIds.Contains(id))
            .Distinct()
            .ToHashSet();

        var projects = await db.Projects
            .Where(p => memberProjectIds.Contains(p.Id) && p.IsActive)
            .OrderBy(p => p.CreatedAt)
            .ToListAsync();

        var methodNoEmoji = StripMethodEmoji(methodClean);
        var prevClean = req.PreviousMethodName?.Trim() ?? "";
        var hasRename = !string.IsNullOrWhiteSpace(prevClean) && !IsSameMethodLabel(prevClean, methodClean);
        var prevNoEmoji = hasRename ? StripMethodEmoji(prevClean) : "";

        foreach (var p in projects)
        {
            var methods = p.GetPaymentMethods();
            var inactives = p.GetInactivePaymentMethods();
            var shouldBeActive = activeSet.Contains(p.Id);

            // אם שונה שם/בעלים של הכרטיס — נקה את השם הישן מכל הפרויקטים ועדכן תנועות היסטוריות כדי למנוע כפילויות
            if (hasRename)
            {
                methods.RemoveAll(m => IsSameMethodLabel(m, prevClean));
                inactives.RemoveAll(m => IsSameMethodLabel(m, prevClean));
                var oldTxs = await db.Transactions
                    .Where(t => t.ProjectId == p.Id && t.PaymentMethodLabel != null)
                    .ToListAsync();
                foreach (var t in oldTxs)
                {
                    if (t.PaymentMethodLabel != null &&
                        (t.PaymentMethodLabel.Equals(prevClean, StringComparison.OrdinalIgnoreCase) ||
                         (!string.IsNullOrEmpty(prevNoEmoji) && StripMethodEmoji(t.PaymentMethodLabel).Equals(prevNoEmoji, StringComparison.OrdinalIgnoreCase))))
                    {
                        t.PaymentMethodLabel = methodClean;
                    }
                }
            }

            if (shouldBeActive)
            {
                var existingIdx = methods.FindIndex(m => IsSameMethodLabel(m, methodClean));
                if (existingIdx < 0)
                {
                    methods.Add(methodClean);
                }
                else
                {
                    methods[existingIdx] = methodClean;
                }
                inactives.RemoveAll(m => IsSameMethodLabel(m, methodClean));
            }
            else
            {
                // בדיקה האם יש עסקאות היסטוריות בכרטיס זה בפרויקט — אם כן, מעבירים לארכיון ללא פגיעה בהיסטוריה
                var txLabels = await db.Transactions
                    .AsNoTracking()
                    .Where(t => t.ProjectId == p.Id && t.PaymentMethodLabel != null)
                    .Select(t => t.PaymentMethodLabel!)
                    .Distinct()
                    .ToListAsync();
                var hasHistory = txLabels.Any(lbl =>
                    lbl.Equals(methodClean, StringComparison.OrdinalIgnoreCase) ||
                    (!string.IsNullOrEmpty(methodNoEmoji) && StripMethodEmoji(lbl).Equals(methodNoEmoji, StringComparison.OrdinalIgnoreCase)));

                if (hasHistory)
                {
                    if (!methods.Any(m => IsSameMethodLabel(m, methodClean)))
                    {
                        methods.Add(methodClean);
                    }
                    if (!inactives.Any(m => IsSameMethodLabel(m, methodClean)))
                    {
                        inactives.Add(methodClean);
                    }
                }
                else
                {
                    methods.RemoveAll(m => IsSameMethodLabel(m, methodClean));
                    inactives.RemoveAll(m => IsSameMethodLabel(m, methodClean));
                }
            }

            p.SetPaymentMethods(methods);
            p.SetInactivePaymentMethods(inactives);
        }

        await db.SaveChangesAsync();
        return Ok(projects.Select(p => ToProjectDto(p)).ToList());
    }
}

/// <summary>משתמשים דינאמיים – מנוהלים בהגדרות בלבד, ללא קיבוע.</summary>
[ApiController]
[Route("api/projects/{projectId:guid}/users")]
public class ProjectUsersController(AppDbContext db) : ControllerBase
{
    public record UpdateProjectUserRequest(string? Name, string? Role, string? Avatar);

    private static string ExtractFirstName(string? fullName)
    {
        var trimmed = (fullName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed)) return "";
        var spaceIdx = trimmed.IndexOf(' ');
        return spaceIdx > 0 ? trimmed[..spaceIdx] : trimmed;
    }

    private static bool NamesMatchMember(string projectUserName, string appUserDisplayName)
    {
        var pu = projectUserName.Trim();
        var dn = appUserDisplayName.Trim();
        if (string.IsNullOrEmpty(pu) || string.IsNullOrEmpty(dn)) return false;
        if (pu.Equals(dn, StringComparison.OrdinalIgnoreCase)) return true;
        var dnFirst = ExtractFirstName(dn);
        if (!string.IsNullOrEmpty(dnFirst) && pu.Equals(dnFirst, StringComparison.OrdinalIgnoreCase)) return true;
        var puFirst = ExtractFirstName(pu);
        if (!string.IsNullOrEmpty(puFirst) && puFirst.Equals(dn, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    [HttpGet]
    public async Task<List<ProjectUserDto>> Get(Guid projectId)
    {
        var members = await db.ProjectMembers
            .AsNoTracking()
            .Include(m => m.AppUser)
            .Where(m => m.ProjectId == projectId)
            .ToListAsync();

        var allSystemNames = await db.AppUsers
            .AsNoTracking()
            .Select(u => u.DisplayName)
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .ToListAsync();

        var existingUsers = await db.ProjectUsers
            .Where(u => u.ProjectId == projectId)
            .OrderBy(u => u.CreatedAt)
            .ToListAsync();

        // 1. ניקוי בטוח של כפילות (למשל "יוסי" קיים + "יוסי לוי" שנוצר אוטומטית) — מוחק רק כפילות ריקה ללא עסקאות היסטוריות!
        var dirty = false;
        foreach (var m in members)
        {
            var dn = m.AppUser?.DisplayName?.Trim();
            if (string.IsNullOrWhiteSpace(dn)) continue;
            var matches = existingUsers.Where(pu => NamesMatchMember(pu.Name, dn)).ToList();
            if (matches.Count > 1)
            {
                // נשאיר את הראשון (הותיק ביותר / זה שיש לו תנועות) וננקה כפילויות ללא תנועות
                var txCounts = new Dictionary<Guid, int>();
                foreach (var pu in matches)
                {
                    txCounts[pu.Id] = await db.Transactions.CountAsync(t => t.ExecutedByUserId == pu.Id);
                }
                var keeper = matches
                    .OrderByDescending(pu => txCounts[pu.Id])
                    .ThenBy(pu => pu.CreatedAt)
                    .First();
                foreach (var dup in matches.Where(pu => pu.Id != keeper.Id))
                {
                    if (txCounts[dup.Id] == 0)
                    {
                        db.ProjectUsers.Remove(dup);
                        existingUsers.Remove(dup);
                        dirty = true;
                    }
                }
            }
        }

        // 2. וידוא שלכל חבר בפרויקט המסומן כמבצע עסקאות יש רשומת ProjectUser אחת (כולל התאמה לשם פרטי)
        foreach (var m in members.Where(x => x.IsTransactionExecutor && !string.IsNullOrWhiteSpace(x.AppUser?.DisplayName)))
        {
            var dn = m.AppUser.DisplayName.Trim();
            if (!existingUsers.Any(pu => NamesMatchMember(pu.Name, dn)))
            {
                var created = new ProjectUser
                {
                    ProjectId = projectId,
                    Name = ExtractFirstName(dn),
                    Role = m.Role == MemberRole.Owner ? "מנהל/ת" : "שותף/ה",
                    Avatar = "🧑",
                    IsActiveDefault = existingUsers.Count == 0 && !dirty
                };
                db.ProjectUsers.Add(created);
                existingUsers.Add(created);
                dirty = true;
            }
        }
        if (dirty)
        {
            await db.SaveChangesAsync();
        }

        // 3. סינון: שותפים מופיעים ברשימת מבצעי העסקה רק אם הם משויכים לפרויקט זה ומסומנים כמבצעי עסקאות.
        var seenMemberIds = new HashSet<Guid>();
        var filtered = new List<ProjectUser>();
        foreach (var u in existingUsers)
        {
            var matchedMember = members.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.AppUser?.DisplayName) && NamesMatchMember(u.Name, m.AppUser.DisplayName));
            if (matchedMember is not null)
            {
                if (!matchedMember.IsTransactionExecutor) continue;
                if (!seenMemberIds.Add(matchedMember.AppUserId)) continue;
                filtered.Add(u);
                continue;
            }
            // אם השם שייך למשתמש מערכת אחר שאינו משויך לפרויקט זה — אל תציג אותו כאן
            if (allSystemNames.Any(sn => NamesMatchMember(u.Name, sn)))
            {
                continue;
            }
            filtered.Add(u);
        }

        // הגנת בטיחות: אם כל החברים סומנו כ"לא מבצע עסקאות", משאירים חלופה ראשונה כדי שטופס הוצאה לא ייתקע ריק
        if (filtered.Count == 0 && existingUsers.Count > 0)
        {
            filtered = [existingUsers[0]];
        }

        return filtered
            .Select(u => new ProjectUserDto(u.Id, u.Name, u.Role, u.Avatar, u.IsActiveDefault))
            .ToList();
    }

    [HttpPost]
    public async Task<ActionResult<ProjectUserDto>> Add(Guid projectId, CreateProjectUserRequest r)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return BadRequest("שם משתמש חובה");
        var isFirst = !await db.ProjectUsers.AnyAsync(u => u.ProjectId == projectId);
        var u = new ProjectUser { ProjectId = projectId, Name = r.Name.Trim(), Role = r.Role, Avatar = string.IsNullOrWhiteSpace(r.Avatar) ? "🧑" : r.Avatar, IsActiveDefault = isFirst };
        db.ProjectUsers.Add(u);
        await db.SaveChangesAsync();
        return CreatedAtAction(nameof(Get), new { projectId }, new ProjectUserDto(u.Id, u.Name, u.Role, u.Avatar, u.IsActiveDefault));
    }

    [HttpPut("{userId:guid}")]
    public async Task<ActionResult<ProjectUserDto>> Update(Guid projectId, Guid userId, UpdateProjectUserRequest r)
    {
        var u = await db.ProjectUsers.FirstOrDefaultAsync(x => x.ProjectId == projectId && x.Id == userId);
        if (u is null) return NotFound();
        if (!string.IsNullOrWhiteSpace(r.Name)) u.Name = r.Name.Trim();
        if (!string.IsNullOrWhiteSpace(r.Role)) u.Role = r.Role.Trim();
        if (!string.IsNullOrWhiteSpace(r.Avatar)) u.Avatar = r.Avatar.Trim();
        await db.SaveChangesAsync();
        return Ok(new ProjectUserDto(u.Id, u.Name, u.Role, u.Avatar, u.IsActiveDefault));
    }

    [HttpPut("{userId:guid}/activate")]
    public async Task<IActionResult> SetActive(Guid projectId, Guid userId)
    {
        var users = await db.ProjectUsers.Where(u => u.ProjectId == projectId).ToListAsync();
        if (users.All(u => u.Id != userId)) return NotFound();
        users.ForEach(u => u.IsActiveDefault = u.Id == userId);
        await db.SaveChangesAsync();
        return NoContent();
    }

    [HttpDelete("{userId:guid}")]
    public async Task<IActionResult> Delete(Guid projectId, Guid userId)
    {
        var count = await db.ProjectUsers.CountAsync(u => u.ProjectId == projectId);
        if (count <= 1) return BadRequest("חובה להשאיר לפחות משתמש אחד");
        if (await db.Transactions.AnyAsync(t => t.ExecutedByUserId == userId))
            return Conflict("למשתמש יש תנועות היסטוריות – לא ניתן למחוק");
        var u = await db.ProjectUsers.FirstOrDefaultAsync(x => x.ProjectId == projectId && x.Id == userId);
        if (u is null) return NotFound();
        db.ProjectUsers.Remove(u);
        if (u.IsActiveDefault)
            (await db.ProjectUsers.FirstAsync(x => x.ProjectId == projectId && x.Id != userId)).IsActiveDefault = true;
        await db.SaveChangesAsync();
        return NoContent();
    }
}

[ApiController]
[Route("api/projects/{projectId:guid}/income-categories")]
public class IncomeCategoriesController(AppDbContext db, Microsoft.AspNetCore.SignalR.IHubContext<MoneyPlus.Api.Hubs.BudgetHub> hub) : ControllerBase
{
    private static string NormalizePlanningPolicy(string? policy) => policy?.Trim() switch
    {
        "fixed" => "fixed",
        "lastActual" => "lastActual",
        "avg3m" => "avg3m",
        "oneTime" => "oneTime",
        _ => "auto"
    };

    [HttpGet]
    public async Task<List<IncomeCategoryDto>> Get(Guid projectId, [FromQuery] int? year, [FromQuery] int? month)
    {
        var cats = await db.IncomeCategories.AsNoTracking().Where(c => c.ProjectId == projectId).OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ToListAsync();
        if (year.HasValue && month.HasValue)
        {
            var y = year.Value;
            var m = month.Value;
            var cycleDay = await PeriodMath.GetCycleStartDayAsync(db, projectId);
            var (from, to) = PeriodMath.Range(y, m, cycleDay);
            var activeCatIds = await db.Incomes.AsNoTracking()
                .Where(i => i.ProjectId == projectId && i.Date >= from && i.Date <= to)
                .Select(i => i.IncomeCategoryId)
                .Distinct()
                .ToListAsync();
            var activeSet = activeCatIds.ToHashSet();
            var projectMax = BudgetRolloverHelper.FindMaxMonth(cats.Select(c => c.GetMonthlyBudgets()));

            return cats
                .Where(c => c.IsActiveInMonth(y, m, activeSet.Contains(c.Id), projectMax))
                .Select(c => new IncomeCategoryDto(c.Id, c.Name, c.Icon, c.GetPlannedForMonth(y, m, projectMax), NormalizePlanningPolicy(c.PlanningPolicy)))
                .ToList();
        }

        return cats.Select(c => new IncomeCategoryDto(c.Id, c.Name, c.Icon, c.MonthlyPlannedAmount, NormalizePlanningPolicy(c.PlanningPolicy))).ToList();
    }

    [HttpPut("reorder")]
    public async Task<IActionResult> Reorder(Guid projectId, ReorderCategoriesRequest r)
    {
        var cats = await db.IncomeCategories.Where(c => c.ProjectId == projectId).ToListAsync();
        var orderMap = new Dictionary<Guid, int>();
        if (r.OrderedIds is { Count: > 0 })
        {
            for (var i = 0; i < r.OrderedIds.Count; i++)
                orderMap[r.OrderedIds[i]] = i + 1;
        }
        foreach (var c in cats)
        {
            c.SortOrder = orderMap.TryGetValue(c.Id, out var pos) ? pos : 0;
        }
        await db.SaveChangesAsync();
        try { await hub.Clients.Group(MoneyPlus.Api.Hubs.BudgetHub.ProjectGroup(projectId)).SendAsync("CategoriesReordered", new { projectId, kind = "income" }); } catch { }
        return Ok(new { ok = true });
    }

    [HttpPost]
    public async Task<ActionResult<IncomeCategoryDto>> Create(Guid projectId, CreateIncomeCategoryRequest r, [FromQuery] int? year, [FromQuery] int? month)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return BadRequest("שם קטגוריה חובה");
        var cleanName = r.Name.Trim();
        var existing = await db.IncomeCategories.FirstOrDefaultAsync(x => x.ProjectId == projectId && x.Name.ToLower() == cleanName.ToLower());
        if (existing is not null)
        {
            if (year.HasValue && month.HasValue)
            {
                var budgets = existing.GetMonthlyBudgets();
                var key = $"{month.Value:D2}/{year.Value}";
                budgets[key] = r.MonthlyPlannedAmount;
                existing.SetMonthlyBudgets(budgets);
                if (!string.IsNullOrWhiteSpace(r.PlanningPolicy)) existing.PlanningPolicy = NormalizePlanningPolicy(r.PlanningPolicy);
                await db.SaveChangesAsync();
                return Ok(new IncomeCategoryDto(existing.Id, existing.Name, existing.Icon, r.MonthlyPlannedAmount, NormalizePlanningPolicy(existing.PlanningPolicy)));
            }
            return Conflict(new { message = $"קטגוריית הכנסה בשם '{cleanName}' כבר קיימת בפרויקט" });
        }

        var c = new IncomeCategory
        {
            ProjectId = projectId,
            Name = cleanName,
            Icon = string.IsNullOrWhiteSpace(r.Icon) ? "🪙" : r.Icon,
            MonthlyPlannedAmount = r.MonthlyPlannedAmount,
            PlanningPolicy = NormalizePlanningPolicy(r.PlanningPolicy)
        };
        if (year.HasValue && month.HasValue)
        {
            var key = $"{month.Value:D2}/{year.Value}";
            c.SetMonthlyBudgets(new Dictionary<string, decimal> { [key] = r.MonthlyPlannedAmount });
        }
        db.IncomeCategories.Add(c);
        await db.SaveChangesAsync();
        return CreatedAtAction(nameof(Get), new { projectId }, new IncomeCategoryDto(c.Id, c.Name, c.Icon, c.MonthlyPlannedAmount, NormalizePlanningPolicy(c.PlanningPolicy)));
    }

    [HttpPut("batch-plan")]
    public async Task<ActionResult<object>> BatchPlan(Guid projectId, [FromBody] BatchPlanCategoriesRequest r)
    {
        if (r.Year < 2000 || r.Year > 2100 || r.Month < 1 || r.Month > 12)
            return BadRequest("תאריך חודש יעד אינו תקין");
        if (r.Items is null || r.Items.Count == 0)
            return BadRequest("לא נבחרו קטגוריות הכנסה לעדכון");

        var cats = await db.IncomeCategories.Where(c => c.ProjectId == projectId).ToListAsync();
        var catById = cats.ToDictionary(c => c.Id);
        var key = $"{r.Month:D2}/{r.Year}";
        int updated = 0;

        foreach (var item in r.Items)
        {
            if (!catById.TryGetValue(item.CategoryId, out var c)) continue;
            var budgets = c.GetMonthlyBudgets();
            budgets[key] = item.Hidden ? -1m : Math.Max(0m, item.PlannedAmount);
            c.SetMonthlyBudgets(budgets);
            if (!string.IsNullOrWhiteSpace(item.PlanningPolicy))
            {
                c.PlanningPolicy = NormalizePlanningPolicy(item.PlanningPolicy);
            }
            updated++;
        }

        await db.SaveChangesAsync();
        return Ok(new { updatedCount = updated, year = r.Year, month = r.Month });
    }

    [HttpPut("{id:guid}")]
    public async Task<ActionResult<IncomeCategoryDto>> Update(Guid projectId, Guid id, UpdateIncomeCategoryRequest r, [FromQuery] int? year, [FromQuery] int? month)
    {
        if (string.IsNullOrWhiteSpace(r.Name)) return BadRequest("שם קטגוריה חובה");
        var c = await db.IncomeCategories.FirstOrDefaultAsync(x => x.ProjectId == projectId && x.Id == id);
        if (c is null) return NotFound();
        c.Name = r.Name.Trim();
        if (!string.IsNullOrWhiteSpace(r.Icon)) c.Icon = r.Icon;
        if (!string.IsNullOrWhiteSpace(r.PlanningPolicy)) c.PlanningPolicy = NormalizePlanningPolicy(r.PlanningPolicy);

        var budgets = c.GetMonthlyBudgets();
        if (year.HasValue && month.HasValue)
        {
            var key = $"{month.Value:D2}/{year.Value}";
            budgets[key] = r.MonthlyPlannedAmount;
            c.SetMonthlyBudgets(budgets);
        }
        else
        {
            c.MonthlyPlannedAmount = r.MonthlyPlannedAmount;
        }

        await db.SaveChangesAsync();
        var planned = year.HasValue && month.HasValue ? c.GetPlannedForMonth(year.Value, month.Value) : c.MonthlyPlannedAmount;
        return Ok(new IncomeCategoryDto(c.Id, c.Name, c.Icon, planned, NormalizePlanningPolicy(c.PlanningPolicy)));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid projectId, Guid id, [FromQuery] int? year, [FromQuery] int? month)
    {
        var c = await db.IncomeCategories.FirstOrDefaultAsync(x => x.ProjectId == projectId && x.Id == id);
        if (c is null) return NotFound();

        if (year.HasValue && month.HasValue)
        {
            var budgets = c.GetMonthlyBudgets();
            var key = $"{month.Value:D2}/{year.Value}";
            budgets[key] = -1m;
            c.SetMonthlyBudgets(budgets);
            await db.SaveChangesAsync();
            return NoContent();
        }

        var related = await db.Incomes.Where(i => i.IncomeCategoryId == id).ToListAsync();
        if (related.Count > 0)
        {
            db.Incomes.RemoveRange(related);
        }
        db.IncomeCategories.Remove(c);
        await db.SaveChangesAsync();
        return NoContent();
    }
}
