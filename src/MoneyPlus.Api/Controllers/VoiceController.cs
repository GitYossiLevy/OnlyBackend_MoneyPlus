using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using MoneyPlus.Api.Data;
using MoneyPlus.Api.Services;
using MoneyPlus.Core.Entities;

namespace MoneyPlus.Api.Controllers;

public record VoiceDraftPayload(
    string Kind,
    decimal? Amount,
    string? CategoryId,
    string? CategoryName,
    string? Description,
    string? PaymentMethod,
    string? PaymentMethodLabel,
    string? ReceiptType,
    string? Date,
    int Installments = 1
);

public record VoiceInterpretRequest(
    string? AudioBase64,
    string? MimeType,
    string? Text,
    VoiceDraftPayload? CurrentDraft,
    string? ExpectedField,
    string? TodayIso
);

public record VoiceInterpretResponse(
    bool GeminiConfigured,
    string Transcript,
    string Intent, // update | confirm | cancel | restart | edit_field
    string? EditField,
    string Kind,
    decimal? Amount,
    Guid? CategoryId,
    string? CategoryName,
    string? Description,
    string? PaymentMethod,
    string? PaymentMethodLabel,
    string? ReceiptType,
    string? Date,
    int? Installments,
    string? ReplyText,
    string? Error
);

[ApiController]
[Route("api/projects/{projectId:guid}/voice")]
public class VoiceController(AppDbContext db, IConfiguration config, ILogger<VoiceController> logger) : ControllerBase
{
    private static readonly HttpClient SharedHttp = new() { Timeout = TimeSpan.FromSeconds(25) };
    private static string? _cachedWorkingModel;
    private static readonly string[] FallbackModels =
    [
        "gemini-2.5-flash-lite",
        "gemini-2.5-flash",
        "gemini-flash-latest",
        "gemini-flash-lite-latest",
        "gemini-3-flash-preview",
        "gemini-3.5-flash-lite"
    ];

    [HttpGet("status")]
    public ActionResult<object> Status()
    {
        var hasKey = !string.IsNullOrWhiteSpace(ResolveApiKey());
        return Ok(new { geminiConfigured = hasKey });
    }

    [HttpPost("interpret")]
    public async Task<ActionResult<VoiceInterpretResponse>> Interpret(Guid projectId, [FromBody] VoiceInterpretRequest req)
    {
        var apiKey = ResolveApiKey();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return Ok(new VoiceInterpretResponse(
                false, "", "update", null, req.CurrentDraft?.Kind ?? "expense",
                null, null, null, null, null, null, null, null, null,
                null, "מפתח GEMINI_API_KEY לא מוגדר בשרת."
            ));
        }

        if (string.IsNullOrWhiteSpace(req.AudioBase64) && string.IsNullOrWhiteSpace(req.Text))
            return BadRequest("נדרש אודיו או טקסט לפענוח");

        var project = await db.Projects.AsNoTracking().FirstOrDefaultAsync(p => p.Id == projectId);
        if (project is null) return NotFound("פרויקט לא נמצא");

        // Privacy-First: שולחים ל-Gemini אך ורק שמות קטגוריות (ללא סכומים, ללא היסטוריה וללא רשימת כרטיסי האשראי!)
        var expenseCategories = await db.Categories.AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .Select(c => new { c.Id, c.Name })
            .ToListAsync();

        var incomeCategories = await db.IncomeCategories.AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .OrderBy(c => c.SortOrder).ThenBy(c => c.Name)
            .Select(c => new { c.Id, c.Name })
            .ToListAsync();

        var todayIso = !string.IsNullOrWhiteSpace(req.TodayIso)
            ? req.TodayIso.Trim()
            : DateOnly.FromDateTime(DateTime.Today).ToString("yyyy-MM-dd");

        var draft = req.CurrentDraft;
        var currentKind = string.Equals(draft?.Kind, "income", StringComparison.OrdinalIgnoreCase) ? "income" : "expense";

        var systemPrompt = BuildSystemPrompt(
            todayIso,
            currentKind,
            req.ExpectedField,
            draft,
            expenseCategories.Select(c => c.Name).ToList(),
            incomeCategories.Select(c => c.Name).ToList()
        );

        var parts = new List<object> { new { text = systemPrompt } };
        if (!string.IsNullOrWhiteSpace(req.AudioBase64))
        {
            var cleanMime = string.IsNullOrWhiteSpace(req.MimeType) ? "audio/mp4" : req.MimeType.Split(';')[0].Trim();
            parts.Add(new
            {
                inline_data = new
                {
                    mime_type = cleanMime,
                    data = req.AudioBase64.Trim()
                }
            });
        }
        if (!string.IsNullOrWhiteSpace(req.Text))
        {
            parts.Add(new { text = $"המשתמש אמר: {req.Text.Trim()}" });
        }

        var geminiPayload = new
        {
            contents = new[] { new { role = "user", parts } },
            generationConfig = new
            {
                temperature = 0.1,
                responseMimeType = "application/json"
            }
        };

        try
        {
            var payloadJson = JsonSerializer.Serialize(geminiPayload);
            var (ok, statusCode, rawBody, usedModel) = await CallGeminiWithFallbackAsync(apiKey, payloadJson);

            if (!ok)
            {
                var shortDetail = ExtractGeminiErrorMessage(rawBody);
                logger.LogWarning("Gemini voice API returned {StatusCode} (model={Model}): {Body}", statusCode, usedModel, rawBody.Length > 300 ? rawBody[..300] : rawBody);
                return Ok(new VoiceInterpretResponse(
                    true, "", "update", null, currentKind,
                    null, null, null, null, null, null, null, null, null,
                    null, string.IsNullOrWhiteSpace(shortDetail)
                        ? $"שגיאה בתקשורת עם Gemini ({statusCode})"
                        : $"שגיאה מ-Gemini ({statusCode}): {shortDetail}"
                ));
            }

            using var doc = JsonDocument.Parse(rawBody);
            var jsonText = doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString() ?? "{}";

            // ניקוי גדרות markdown במקרה שהמודל עטף את ה-JSON
            jsonText = jsonText.Trim();
            if (jsonText.StartsWith("```"))
            {
                var firstNewline = jsonText.IndexOf('\n');
                var lastFence = jsonText.LastIndexOf("```", StringComparison.Ordinal);
                if (firstNewline > 0 && lastFence > firstNewline)
                    jsonText = jsonText[(firstNewline + 1)..lastFence].Trim();
            }

            using var parsed = JsonDocument.Parse(jsonText);
            var root = parsed.RootElement;

            var transcript = GetStr(root, "transcript") ?? req.Text ?? "";
            var intent = GetStr(root, "intent") ?? "update";
            var editField = GetStr(root, "editField");
            var kind = GetStr(root, "kind") ?? currentKind;
            kind = string.Equals(kind, "income", StringComparison.OrdinalIgnoreCase) ? "income" : "expense";

            var amount = GetDecimal(root, "amount");
            var rawCategoryName = GetStr(root, "categoryName");
            var description = GetStr(root, "description");
            var paymentHint = GetStr(root, "paymentHint");
            var date = GetStr(root, "date");
            var installments = GetInt(root, "installments");
            var receiptType = GetStr(root, "receiptType");
            var replyText = GetStr(root, "replyText");

            // 1. התאמת קטגוריה מקומית מול בסיס הנתונים
            Guid? matchedCatId = null;
            string? matchedCatName = null;
            if (kind == "expense")
            {
                if (!string.IsNullOrWhiteSpace(rawCategoryName))
                {
                    var match = MatchBestCategory(rawCategoryName, expenseCategories.Select(c => (c.Id, c.Name)).ToList());
                    if (match is not null)
                    {
                        matchedCatId = match.Value.Id;
                        matchedCatName = match.Value.Name;
                    }
                }
                // אם לא נאמרה קטגוריה אבל יש תיאור/עסק — ננסה להציע מהמנוע הלומד המקומי!
                if (matchedCatId is null && !string.IsNullOrWhiteSpace(description) && string.IsNullOrWhiteSpace(draft?.CategoryId))
                {
                    var (sugId, conf, _) = await CategorySuggestionService.SuggestCategoryWithSourceAsync(db, projectId, description, transcript);
                    if (sugId.HasValue && conf >= 0.75)
                    {
                        var cat = expenseCategories.FirstOrDefault(c => c.Id == sugId.Value);
                        if (cat is not null)
                        {
                            matchedCatId = cat.Id;
                            matchedCatName = cat.Name;
                        }
                    }
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(rawCategoryName))
                {
                    var match = MatchBestCategory(rawCategoryName, incomeCategories.Select(c => (c.Id, c.Name)).ToList());
                    if (match is not null)
                    {
                        matchedCatId = match.Value.Id;
                        matchedCatName = match.Value.Name;
                    }
                }
            }

            // 2. התאמת כרטיס אשראי / אמצעי תשלום 100% מקומית בשרת (ללא שליחת הכרטיסים ל-Gemini!)
            string? matchedPm = null;
            string? matchedPmLabel = null;
            if (kind == "expense")
            {
                var hintSource = !string.IsNullOrWhiteSpace(paymentHint) ? paymentHint : transcript;
                if (!string.IsNullOrWhiteSpace(hintSource))
                {
                    var activeCards = GetActiveProjectPaymentMethods(project);
                    var pmMatch = MatchLocalPaymentMethod(hintSource, activeCards);
                    if (pmMatch is not null)
                    {
                        matchedPm = pmMatch.Value.Method;
                        matchedPmLabel = pmMatch.Value.Label;
                    }
                }
            }

            return Ok(new VoiceInterpretResponse(
                true,
                transcript,
                intent,
                editField,
                kind,
                amount,
                matchedCatId,
                matchedCatName,
                description,
                matchedPm,
                matchedPmLabel,
                receiptType,
                date,
                installments,
                replyText,
                null
            ));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error interpreting voice input with Gemini");
            return Ok(new VoiceInterpretResponse(
                true, "", "update", null, currentKind,
                null, null, null, null, null, null, null, null, null,
                null, "לא הצלחתי לפענח את ההקלטה, נסה שוב."
            ));
        }
    }

    private string? ResolveApiKey()
    {
        var raw = Environment.GetEnvironmentVariable("GEMINI_API_KEY") ?? config["GEMINI_API_KEY"];
        return raw?.Trim().Trim('"', '\'');
    }

    private async Task<(bool Ok, int StatusCode, string Body, string Model)> CallGeminiWithFallbackAsync(string apiKey, string payloadJson)
    {
        var candidates = new List<string>();
        var envModel = Environment.GetEnvironmentVariable("GEMINI_VOICE_MODEL")?.Trim();
        if (!string.IsNullOrWhiteSpace(envModel)) candidates.Add(envModel);
        if (!string.IsNullOrWhiteSpace(_cachedWorkingModel) && !candidates.Contains(_cachedWorkingModel))
            candidates.Add(_cachedWorkingModel);
        foreach (var m in FallbackModels)
        {
            if (!candidates.Contains(m)) candidates.Add(m);
        }

        int lastStatus = 0;
        string lastBody = "";
        string lastModel = candidates[0];

        foreach (var model in candidates)
        {
            lastModel = model;
            var (ok, code, body) = await PostGenerateContentAsync(apiKey, model, payloadJson);
            if (ok)
            {
                _cachedWorkingModel = model;
                return (true, code, body, model);
            }
            lastStatus = code;
            lastBody = body;
            // Fallback automatically on 404 (not found), 503 (high demand), 429 (quota/rate limit), or 500 (transient)
            if (code != 404 && code != 503 && code != 429 && code != 500)
                return (false, code, body, model);
        }

        // Dynamic model discovery fallback: try ALL active Flash models returned by Google (newest first)
        var discoveredList = await DiscoverAvailableFlashModelsAsync(apiKey);
        foreach (var discovered in discoveredList)
        {
            if (candidates.Contains(discovered)) continue;
            lastModel = discovered;
            var (ok, code, body) = await PostGenerateContentAsync(apiKey, discovered, payloadJson);
            if (ok)
            {
                _cachedWorkingModel = discovered;
                return (true, code, body, discovered);
            }
            lastStatus = code;
            lastBody = body;
            if (code != 404 && code != 503 && code != 429 && code != 500)
                return (false, code, body, discovered);
        }

        return (false, lastStatus, lastBody, lastModel);
    }

    private static async Task<(bool Ok, int StatusCode, string Body)> PostGenerateContentAsync(string apiKey, string model, string payloadJson)
    {
        var cleanModel = model.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? model[7..] : model;
        var url = $"https://generativelanguage.googleapis.com/v1beta/models/{cleanModel}:generateContent?key={Uri.EscapeDataString(apiKey)}";
        using var httpReq = new HttpRequestMessage(HttpMethod.Post, url);
        httpReq.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
        httpReq.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

        using var httpRes = await SharedHttp.SendAsync(httpReq);
        var body = await httpRes.Content.ReadAsStringAsync();
        return (httpRes.IsSuccessStatusCode, (int)httpRes.StatusCode, body);
    }

    private static async Task<List<string>> DiscoverAvailableFlashModelsAsync(string apiKey)
    {
        var results = new List<string>();
        try
        {
            var url = $"https://generativelanguage.googleapis.com/v1beta/models?key={Uri.EscapeDataString(apiKey)}";
            using var res = await SharedHttp.GetAsync(url);
            if (!res.IsSuccessStatusCode) return results;
            var json = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("models", out var modelsEl)) return results;

            var flashModels = new List<string>();
            foreach (var m in modelsEl.EnumerateArray())
            {
                var name = m.TryGetProperty("name", out var nEl) ? nEl.GetString() : null;
                if (string.IsNullOrWhiteSpace(name)) continue;
                var supports = false;
                if (m.TryGetProperty("supportedGenerationMethods", out var supEl))
                {
                    foreach (var s in supEl.EnumerateArray())
                    {
                        if (string.Equals(s.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase))
                        {
                            supports = true;
                            break;
                        }
                    }
                }
                if (!supports) continue;
                var shortName = name.StartsWith("models/", StringComparison.OrdinalIgnoreCase) ? name[7..] : name;
                var low = shortName.ToLowerInvariant();
                if (!low.Contains("flash")) continue;
                if (low.Contains("1.0") || low.Contains("1.5") || low.Contains("2.0") ||
                    low.Contains("tts") || low.Contains("image") || low.Contains("thinking") || low.Contains("embedding"))
                    continue;
                flashModels.Add(shortName);
            }
            // Prefer newest versions first (e.g. 3.5 -> 3.0 -> 2.5)
            flashModels.Sort((a, b) => string.Compare(b, a, StringComparison.OrdinalIgnoreCase));
            results.AddRange(flashModels);
        }
        catch { }
        return results;
    }

    private static string? ExtractGeminiErrorMessage(string rawBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawBody);
            if (doc.RootElement.TryGetProperty("error", out var err) && err.TryGetProperty("message", out var msg))
            {
                var s = msg.GetString();
                if (!string.IsNullOrWhiteSpace(s))
                    return s.Length > 220 ? s[..220] : s;
            }
        }
        catch { }
        return null;
    }

    private static string BuildSystemPrompt(
        string todayIso,
        string currentKind,
        string? expectedField,
        VoiceDraftPayload? draft,
        List<string> expenseCategoryNames,
        List<string> incomeCategoryNames)
    {
        var sb = new StringBuilder();
        sb.AppendLine("אתה עוזר קולי פיננסי מדויק בעברית לאפליקציית תקציב משפחתי (MoneyPlus).");
        sb.AppendLine("תמלל את האודיו בעברית וחלץ נתוני הוצאה או הכנסה לפורמט JSON בלבד (ללא טקסט נוסף).");
        sb.AppendLine($"התאריך היום הוא: {todayIso}.");
        sb.AppendLine($"מצב נוכחי: {(currentKind == "income" ? "הכנסה (income)" : "הוצאה (expense)")}.");
        if (!string.IsNullOrWhiteSpace(expectedField))
            sb.AppendLine($"השדה שהמערכת בדיוק שאלה עליו עכשיו: {expectedField}.");
        if (draft is not null)
        {
            sb.AppendLine($"טיוטה קיימת: סכום={draft.Amount?.ToString() ?? "חסר"}, קטגוריה={draft.CategoryName ?? "חסר"}, תיאור={draft.Description ?? "חסר"}, אמצעי תשלום={(string.IsNullOrWhiteSpace(draft.PaymentMethodLabel) ? "חסר" : "נבחר")}, תאריך={draft.Date ?? todayIso}.");
        }
        sb.AppendLine($"רשימת קטגוריות הוצאה אפשריות: {string.Join(" | ", expenseCategoryNames)}");
        sb.AppendLine($"רשימת קטגוריות הכנסה אפשריות: {string.Join(" | ", incomeCategoryNames)}");
        sb.AppendLine();
        sb.AppendLine("כללים חשובים:");
        sb.AppendLine("1. אם המשתמש עונה לאישור סופי ('כן', 'שמור', 'אשר', 'בסדר', 'תשמור') -> intent='confirm'. אם 'לא'/'בטל'/'סגור' -> intent='cancel'. אם 'התחל מחדש'/'אפס' -> intent='restart'. אם מבקש לתקן שדה מסוים בלי לתת ערך חדש -> intent='edit_field' ו-editField='amount|category|description|paymentMethod|date'. אחרת -> intent='update'.");
        sb.AppendLine("2. המר מספרים מדוברים בעברית למספר מדויק (למשל 'מאתיים ושמונים וחצי' -> 280.5, 'עשרים וחמש עשרים' בכרטיס -> paymentHint='2520').");
        sb.AppendLine("3. categoryName חייב להיות בדיוק אחד מהשמות שברשימת הקטגוריות המתאימה (או null אם לא ניתן להסיק).");
        sb.AppendLine("4. description הוא שם בית העסק או תיאור קצר ונקי בעברית (למשל 'שופרסל', 'רמי לוי', 'ארומה', 'משכורת חודשית'). אם expectedField='description' קח את כל התשובה כתיאור.");
        sb.AppendLine("5. paymentHint: חלץ מה שהמשתמש אמר לגבי אמצעי התשלום (4 ספרות כמו '2520', שם כמו 'יוסי'/'ענבר'/'עסק', או 'מזומן'/'ביט'/'פייבוקס'/'העברה'/'צק'). אם לא הזכיר אמצעי תשלום -> null.");
        sb.AppendLine("6. date: רק אם המשתמש ציין תאריך ('אתמול', 'שלשום', 'ב-15 לחודש', '15.11') חשב בפורמט YYYY-MM-DD ביחס להיום. אחרת null.");
        sb.AppendLine("7. החזר JSON בדיוק עם השדות: transcript, intent, editField, kind, amount, categoryName, description, paymentHint, date, installments, receiptType, replyText.");
        return sb.ToString();
    }

    private static List<string> GetActiveProjectPaymentMethods(Project project)
    {
        var all = project.GetPaymentMethods();
        var inactive = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!string.IsNullOrWhiteSpace(project.InactivePaymentMethodsJson))
            {
                var list = JsonSerializer.Deserialize<List<string>>(project.InactivePaymentMethodsJson) ?? new();
                foreach (var x in list) inactive.Add(x);
            }
        }
        catch { }

        return all.Where(pm => !inactive.Contains(pm)).ToList();
    }

    private static (Guid Id, string Name)? MatchBestCategory(string spoken, List<(Guid Id, string Name)> list)
    {
        var norm = spoken.Trim().ToLowerInvariant();
        var exact = list.FirstOrDefault(c => c.Name.Trim().ToLowerInvariant() == norm);
        if (exact.Id != Guid.Empty) return exact;

        var contains = list.FirstOrDefault(c =>
            c.Name.Trim().ToLowerInvariant().Contains(norm) ||
            norm.Contains(c.Name.Trim().ToLowerInvariant()));
        if (contains.Id != Guid.Empty) return contains;

        return null;
    }

    private static (string Method, string Label)? MatchLocalPaymentMethod(string hint, List<string> activeCards)
    {
        var norm = hint.Trim().ToLowerInvariant();

        // 1. התאמה לפי 4 ספרות אחרונות
        var digitsMatches = Regex.Matches(norm, @"\b(\d{4})\b");
        foreach (Match m in digitsMatches)
        {
            var d4 = m.Groups[1].Value;
            var card = activeCards.FirstOrDefault(c => c.Contains(d4));
            if (card is not null) return ("CreditCard", card);
        }

        // 2. אמצעי תשלום כלליים
        if (norm.Contains("מזומן")) return ("Cash", "מזומן");
        if (norm.Contains("ביט") || norm.Contains("bit")) return ("Bit", "ביט");
        if (norm.Contains("פייבוקס") || norm.Contains("paybox")) return ("Paybox", "פייבוקס");
        if (norm.Contains("העברה")) return ("BankTransfer", "העברה בנקאית");
        if (norm.Contains("צ'ק") || norm.Contains("צ׳ק") || norm.Contains("צק") || norm.Contains("שיק")) return ("Check", "צ׳ק");

        // 3. התאמה לפי שם כרטיס (עסק / יוסי / ענבר וכו')
        var tokens = Regex.Split(norm, @"[\s,./()-]+")
            .Select(w => w.Length > 2 ? Regex.Replace(w, "^[בלמהושכ]", "") : w)
            .Where(w => w.Length >= 2 && w != "כרטיס" && w != "אשראי" && w != "ויזה")
            .ToHashSet();

        string? bestCard = null;
        int bestScore = 0;
        foreach (var card in activeCards)
        {
            var cardTokens = Regex.Split(card.ToLowerInvariant(), @"[\s,./()-]+")
                .Where(w => w.Length >= 2);
            var score = cardTokens.Count(ct => tokens.Contains(ct));
            if (score > bestScore)
            {
                bestScore = score;
                bestCard = card;
            }
        }
        if (bestCard is not null && bestScore > 0)
            return ("CreditCard", bestCard);

        return null;
    }

    private static string? GetStr(JsonElement root, string prop)
    {
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        var s = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
        return string.IsNullOrWhiteSpace(s) || s == "null" ? null : s.Trim();
    }

    private static decimal? GetDecimal(JsonElement root, string prop)
    {
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDecimal(out var d) && d > 0) return d;
        if (el.ValueKind == JsonValueKind.String && decimal.TryParse(el.GetString()?.Replace(",", ""), out var ds) && ds > 0) return ds;
        return null;
    }

    private static int? GetInt(JsonElement root, string prop)
    {
        if (!root.TryGetProperty(prop, out var el) || el.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var i) && i > 0) return i;
        if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out var isv) && isv > 0) return isv;
        return null;
    }
}
