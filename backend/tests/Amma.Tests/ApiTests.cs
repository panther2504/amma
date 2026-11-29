using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Amma.Api.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Amma.Tests;

public class AmmaFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Amma", "");
        builder.UseSetting("Database:InMemoryName", "amma-tests-" + Guid.NewGuid().ToString("N"));
        builder.UseSetting("Jwt:SigningKey", "test-signing-key-0123456789abcdef0123456789");
        builder.UseSetting("Otp:ReturnCodeInResponse", "true");
        builder.UseSetting("Content:IncludeUnreviewed", "true");
        builder.UseSetting("Reminders:Enabled", "false");
        builder.UseSetting("RateLimits:AuthPerMinute", "1000");
        builder.UseSetting("Storage:RootPath", Path.Combine(Path.GetTempPath(), "amma-tests-" + Guid.NewGuid().ToString("N")));
    }
}

public class ApiTests(AmmaFactory factory) : IClassFixture<AmmaFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
    private static long _phone = 7000000000;

    private async Task<(HttpClient client, AuthResponse auth)> SignInAsync(string? phone = null)
    {
        phone ??= Interlocked.Increment(ref _phone).ToString();
        var c = factory.CreateClient();
        var otp = await (await c.PostAsJsonAsync("/api/v1/auth/otp/request", new { destination = phone })).Content.ReadFromJsonAsync<OtpRequestResponse>(Json);
        Assert.NotNull(otp?.DevCode);
        var res = await c.PostAsJsonAsync("/api/v1/auth/otp/verify", new { destination = phone, code = otp!.DevCode });
        res.EnsureSuccessStatusCode();
        var auth = (await res.Content.ReadFromJsonAsync<AuthResponse>(Json))!;
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.AccessToken);
        return (c, auth);
    }

    private static async Task SetupPregnancyAsync(HttpClient c, int weeksAgo = 20)
    {
        var lmp = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5)).AddDays(-weeksAgo * 7);
        var res = await c.PutAsJsonAsync("/api/v1/pregnancy", new { lmp, datingMethod = "lmp", diet = "eggetarian", foodAllergies = new[] { "peanut" } }, Json);
        res.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Protected_endpoints_require_login()
    {
        var res = await factory.CreateClient().GetAsync("/api/v1/dashboard");
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Wrong_otp_is_rejected()
    {
        var c = factory.CreateClient();
        await c.PostAsJsonAsync("/api/v1/auth/otp/request", new { destination = "6000000001" });
        var res = await c.PostAsJsonAsync("/api/v1/auth/otp/verify", new { destination = "6000000001", code = "000000x" });
        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    [Fact]
    public async Task New_user_can_onboard_and_see_dashboard()
    {
        var (c, auth) = await SignInAsync();
        Assert.True(auth.IsNewUser);
        Assert.False(auth.User.HasPregnancy);
        (await c.PutAsJsonAsync("/api/v1/me", new { name = "Lakshmi" })).EnsureSuccessStatusCode();
        await SetupPregnancyAsync(c, 20);

        var dash = (await c.GetFromJsonAsync<DashboardDto>("/api/v1/dashboard", Json))!;
        Assert.Equal("Lakshmi", dash.User.Name);
        Assert.Equal(20, dash.Pregnancy!.Gestation.Weeks);
        Assert.Equal("banana", dash.Week!.SizeName);
        Assert.Equal(5, dash.Meals.Count);
        Assert.All(dash.Meals, m => Assert.Equal("egg", m.Diet));
        Assert.Equal(0, dash.Water.Glasses);
    }

    [Fact]
    public async Task Implausible_due_date_is_rejected()
    {
        var (c, _) = await SignInAsync();
        var res = await c.PutAsJsonAsync("/api/v1/pregnancy", new { lmp = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-3), datingMethod = "lmp" }, Json);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
    }

    [Fact]
    public async Task Medicine_doses_can_be_logged()
    {
        var (c, _) = await SignInAsync();
        await SetupPregnancyAsync(c);
        var med = await (await c.PostAsJsonAsync("/api/v1/medications", new { name = "Iron", dosage = "1 tablet", reminderTimes = new[] { "08:00", "20:00" } }, Json))
            .Content.ReadFromJsonAsync<MedicationDto>(Json);
        Assert.Equal(2, med!.ReminderTimes.Count);

        (await c.PostAsJsonAsync($"/api/v1/medications/{med.Id}/log", new { time = "08:00", status = "taken" }, Json)).EnsureSuccessStatusCode();
        var doses = (await c.GetFromJsonAsync<List<DoseDto>>("/api/v1/medications/doses", Json))!;
        Assert.Equal(2, doses.Count);
        Assert.Equal("taken", doses[0].Status?.ToString().ToLowerInvariant());
        Assert.Null(doses[1].Status);

        var bad = await c.PostAsJsonAsync($"/api/v1/medications/{med.Id}/log", new { time = "09:00", status = "taken" }, Json);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
    }

    [Fact]
    public async Task Users_cannot_see_each_others_data()
    {
        var (a, _) = await SignInAsync();
        var (b, _) = await SignInAsync();
        var appt = await (await a.PostAsJsonAsync("/api/v1/appointments", new { title = "Scan", date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3), time = "10:00" }, Json))
            .Content.ReadFromJsonAsync<AppointmentDto>(Json);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/api/v1/appointments/{appt!.Id}")).StatusCode);
        Assert.Empty((await b.GetFromJsonAsync<List<AppointmentDto>>("/api/v1/appointments", Json))!);
    }

    [Fact]
    public async Task High_blood_pressure_returns_advisory_not_diagnosis()
    {
        var (c, _) = await SignInAsync();
        var res = await (await c.PostAsJsonAsync("/api/v1/health/blood-pressure", new { systolic = 150, diastolic = 95 }, Json)).Content.ReadFromJsonAsync<SavedReading<BloodPressureDto>>(Json);
        Assert.Equal("attention", res!.Advisory!.Level);
        Assert.Contains("cannot diagnose", res.Advisory.Message);
    }

    [Fact]
    public async Task Assistant_escalates_emergencies_and_respects_allergies()
    {
        var (c, _) = await SignInAsync();
        await SetupPregnancyAsync(c);
        var emer = await (await c.PostAsJsonAsync("/api/v1/assistant/messages", new { text = "My baby is not moving since morning" })).Content.ReadFromJsonAsync<AskResponse>(Json);
        Assert.True(emer!.Answer.IsEmergency);
        Assert.Contains("108", emer.Answer.Content);

        var allergy = await (await c.PostAsJsonAsync("/api/v1/assistant/messages", new { text = "Can I eat peanut chutney?" })).Content.ReadFromJsonAsync<AskResponse>(Json);
        Assert.Contains("allergy", allergy!.Answer.Content);

        var pine = await (await c.PostAsJsonAsync("/api/v1/assistant/messages", new { text = "Is pineapple safe?" })).Content.ReadFromJsonAsync<AskResponse>(Json);
        Assert.Contains("Pineapple", pine!.Answer.Content);
    }

    [Fact]
    public async Task Mother_controls_family_sharing()
    {
        var (mother, _) = await SignInAsync();
        await SetupPregnancyAsync(mother, 30);
        var partnerPhone = Interlocked.Increment(ref _phone).ToString();
        var invite = await (await mother.PostAsJsonAsync("/api/v1/family", new { name = "Arun", relation = "Husband", phone = partnerPhone, role = "partner" }, Json))
            .Content.ReadFromJsonAsync<FamilyMemberDto>(Json);
        Assert.False(invite!.ShareHealth);

        var (partner, pAuth) = await SignInAsync(partnerPhone);
        Assert.Equal("partner", pAuth.User.Role.ToString().ToLowerInvariant());
        var shared = (await partner.GetFromJsonAsync<List<SharedJourneyDto>>("/api/v1/family/shared-with-me", Json))!;
        Assert.Single(shared);
        Assert.Equal(30, shared[0].Gestation!.Weeks);

        (await mother.PatchAsJsonAsync($"/api/v1/family/{invite.Id}", new { shareBabyUpdates = false, shareAppointments = false })).EnsureSuccessStatusCode();
        shared = (await partner.GetFromJsonAsync<List<SharedJourneyDto>>("/api/v1/family/shared-with-me", Json))!;
        Assert.Null(shared[0].Gestation);
        Assert.Null(shared[0].UpcomingAppointments);
    }

    [Fact]
    public async Task Documents_upload_download_and_delete()
    {
        var (c, _) = await SignInAsync();
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent("%PDF-1.4 test"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "cbc.pdf");
        form.Add(new StringContent("CBC report"), "title");
        form.Add(new StringContent("Blood"), "category");
        var doc = await (await c.PostAsync("/api/v1/documents", form)).Content.ReadFromJsonAsync<DocumentDto>(Json);
        Assert.Equal("cbc.pdf", doc!.FileName);

        var bytes = await c.GetByteArrayAsync($"/api/v1/documents/{doc.Id}/download");
        Assert.Equal("%PDF-1.4 test", System.Text.Encoding.UTF8.GetString(bytes));
        var explain = await c.GetFromJsonAsync<DocumentExplanation>($"/api/v1/documents/{doc.Id}/explain", Json);
        Assert.Contains(explain!.Terms, t => t.Key == "Hb");

        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/v1/documents/{doc.Id}")).StatusCode);
    }

    [Fact]
    public async Task Account_can_be_deleted()
    {
        var (c, auth) = await SignInAsync();
        await SetupPregnancyAsync(c);
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/v1/me")).StatusCode);
        var refresh = await factory.CreateClient().PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = auth.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
    }

    [Fact]
    public async Task Refresh_tokens_rotate()
    {
        var (_, auth) = await SignInAsync();
        var c = factory.CreateClient();
        var next = await (await c.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = auth.RefreshToken })).Content.ReadFromJsonAsync<AuthResponse>(Json);
        Assert.NotEqual(auth.RefreshToken, next!.RefreshToken);
        // The old token can't be reused.
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsJsonAsync("/api/v1/auth/refresh", new { refreshToken = auth.RefreshToken })).StatusCode);
    }

    [Fact]
    public async Task Content_bundle_is_public()
    {
        var bundle = await factory.CreateClient().GetFromJsonAsync<ContentBundle>("/api/v1/content/bundle", Json);
        Assert.Equal(37, bundle!.Weeks.Count);
        Assert.Contains(bundle.Snippets, s => s.Kind == "WarningSign");
    }
}

public class RoutingTests(AmmaFactory factory) : IClassFixture<AmmaFactory>
{
    [Fact]
    public async Task Unknown_api_routes_are_404_not_the_spa()
    {
        var c = factory.CreateClient();
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/api/v1/does-not-exist")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await c.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/api/v1/me"))).StatusCode);
    }
}

public class PrivateAccessTests
{
    [Fact]
    public async Task Only_allowed_numbers_can_sign_in()
    {
        await using var f = new AmmaFactory().WithWebHostBuilder(b => b.UseSetting("Otp:AllowedDestinations:0", "9800000001"));
        var c = f.CreateClient();
        var ok = await c.PostAsJsonAsync("/api/v1/auth/otp/request", new { destination = "+91 98000 00001" });
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        var blocked = await c.PostAsJsonAsync("/api/v1/auth/otp/request", new { destination = "9800000002" });
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
    }
}

public class PinSignInTests
{
    private static WebApplicationFactory<Program> Factory() => new AmmaFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("SignIn:Mode", "pin");
        b.UseSetting("SignIn:SetupCode", "our-family-secret");
        b.UseSetting("Otp:AllowedDestinations:0", "9800000011");
        b.UseSetting("Otp:AllowedDestinations:1", "9800000012");
    });

    [Fact]
    public async Task Pin_setup_login_and_lockout()
    {
        await using var f = Factory();
        var c = f.CreateClient();
        Assert.Equal("pin", (await c.GetFromJsonAsync<AuthConfigResponse>("/api/v1/auth/config"))!.Mode);
        // OTP endpoints are disabled in PIN mode.
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsJsonAsync("/api/v1/auth/otp/request", new { destination = "9800000011" })).StatusCode);
        // Numbers outside the list are refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsJsonAsync("/api/v1/auth/pin/status", new { destination = "9800000099" })).StatusCode);

        var st = await (await c.PostAsJsonAsync("/api/v1/auth/pin/status", new { destination = "9800000011" })).Content.ReadFromJsonAsync<PinStatusResponse>();
        Assert.False(st!.HasPin);
        // Wrong setup code cannot claim the number.
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = "9800000011", setupCode = "guess", pin = "123456" })).StatusCode);
        var setup = await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = "9800000011", setupCode = "our-family-secret", pin = "246810" });
        setup.EnsureSuccessStatusCode();
        // Can't overwrite an existing PIN with the setup code.
        Assert.Equal(HttpStatusCode.Conflict, (await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = "9800000011", setupCode = "our-family-secret", pin = "111111" })).StatusCode);

        (await c.PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "+91 98000 00011", pin = "246810" })).EnsureSuccessStatusCode();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "9800000011", pin = "000000" })).StatusCode);
        // Locked now, even with the right PIN.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await c.PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "9800000011", pin = "246810" })).StatusCode);
    }

    [Fact]
    public async Task Pin_can_be_changed()
    {
        await using var f = Factory();
        var c = f.CreateClient();
        var auth = await (await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = "9800000012", setupCode = "our-family-secret", pin = "1357" })).Content.ReadFromJsonAsync<AuthResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } });
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PutAsJsonAsync("/api/v1/me/pin", new { currentPin = "0000", newPin = "8642" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await c.PutAsJsonAsync("/api/v1/me/pin", new { currentPin = "1357", newPin = "8642" })).StatusCode);
        (await f.CreateClient().PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "9800000012", pin = "8642" })).EnsureSuccessStatusCode();
    }
}

public class OfflineSyncTests
{
    private static async Task<HttpClient> SignedIn(WebApplicationFactory<Program> f, string phone)
    {
        var c = f.CreateClient();
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
        var otp = await (await c.PostAsJsonAsync("/api/v1/auth/otp/request", new { destination = phone })).Content.ReadFromJsonAsync<OtpRequestResponse>(json);
        var auth = await (await c.PostAsJsonAsync("/api/v1/auth/otp/verify", new { destination = phone, code = otp!.DevCode })).Content.ReadFromJsonAsync<AuthResponse>(json);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return c;
    }

    [Fact]
    public async Task Replayed_writes_with_same_idempotency_key_apply_once()
    {
        await using var f = new AmmaFactory();
        var c = await SignedIn(f, "9811100001");
        HttpRequestMessage Req() => new(HttpMethod.Post, "/api/v1/appointments")
        {
            Content = JsonContent.Create(new { title = "Scan", date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2).ToString("yyyy-MM-dd"), time = "10:00" }),
            Headers = { { "Idempotency-Key", "outbox-abc-1" } },
        };
        var first = await c.SendAsync(Req());
        var second = await c.SendAsync(Req());
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.True(second.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(1, System.Text.Json.JsonDocument.Parse(await c.GetStringAsync("/api/v1/appointments")).RootElement.GetArrayLength());
    }

    [Fact]
    public async Task Documents_can_be_stored_in_the_database_encrypted()
    {
        await using var f = new AmmaFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("Storage:Provider", "Database");
            b.UseSetting("Storage:EncryptionKey", Convert.ToBase64String(new byte[32].Select((_, i) => (byte)i).ToArray()));
        });
        var c = await SignedIn(f, "9811100002");
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent("%PDF-1.4 secret"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "scan.pdf"); form.Add(new StringContent("Scan"), "title"); form.Add(new StringContent("Ultrasound"), "category");
        var doc = await (await c.PostAsync("/api/v1/documents", form)).Content.ReadFromJsonAsync<DocumentDto>(new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } });
        Assert.Equal("%PDF-1.4 secret", System.Text.Encoding.UTF8.GetString(await c.GetByteArrayAsync($"/api/v1/documents/{doc!.Id}/download")));

        using var scope = f.Services.CreateScope();
        var stored = scope.ServiceProvider.GetRequiredService<Amma.Infrastructure.Persistence.AmmaDbContext>().StoredFiles.Single();
        Assert.DoesNotContain("secret", System.Text.Encoding.UTF8.GetString(stored.Data));
    }
}

public class SharedAccountTests
{
    [Fact]
    public async Task Both_numbers_share_one_account_with_their_own_pins()
    {
        await using var f = new AmmaFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("SignIn:Mode", "pin");
            b.UseSetting("SignIn:SharedAccount", "true");
            b.UseSetting("SignIn:SetupCode", "our-family-secret");
            b.UseSetting("Otp:AllowedDestinations:0", "9800000021");
            b.UseSetting("Otp:AllowedDestinations:1", "9800000022");
        });
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };
        var c = f.CreateClient();
        var wife = await (await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = "9800000021", setupCode = "our-family-secret", pin = "2468" })).Content.ReadFromJsonAsync<AuthResponse>(json);
        var husband = await (await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = "9800000022", setupCode = "our-family-secret", pin = "1357" })).Content.ReadFromJsonAsync<AuthResponse>(json);
        Assert.True(wife!.IsNewUser);
        Assert.False(husband!.IsNewUser);
        Assert.Equal(wife.User.Id, husband.User.Id);

        // Each keeps their own PIN.
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "9800000022", pin = "2468" })).StatusCode);
        (await c.PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "9800000022", pin = "1357" })).EnsureSuccessStatusCode();

        // Changing the husband's PIN does not change the wife's.
        var hc = f.CreateClient();
        hc.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", husband.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, (await hc.PutAsJsonAsync("/api/v1/me/pin", new { currentPin = "1357", newPin = "9753" })).StatusCode);
        (await c.PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "9800000021", pin = "2468" })).EnsureSuccessStatusCode();
        (await c.PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "9800000022", pin = "9753" })).EnsureSuccessStatusCode();
    }
}

public class AppReleaseTests
{
    [Fact]
    public void Parses_version_and_apk_link_from_github_release()
    {
        const string json = """
        {"body":"Built from abc1234.\nversionCode: 17\nversionName: 1.0.17","published_at":"2026-11-28T10:00:00Z",
         "assets":[{"name":"Amma.apk","browser_download_url":"https://github.com/x/y/releases/download/android-latest/Amma.apk"}]}
        """;
        var r = Amma.Api.Controllers.AppReleaseController.ParseRelease(json)!;
        Assert.Equal(17, r.VersionCode);
        Assert.Equal("1.0.17", r.VersionName);
        Assert.EndsWith("/Amma.apk", r.DownloadUrl);
        Assert.Equal("Built from abc1234.", r.Notes);
    }

    [Fact]
    public void Parses_version_json_published_next_to_the_apk()
    {
        var r = Amma.Api.Controllers.AppReleaseController.ParseVersionJson("""{"versionCode":4,"versionName":"1.0.4","notes":"Built from abc"}""", "panther2504/amma")!;
        Assert.Equal(4, r.VersionCode);
        Assert.Equal("https://github.com/panther2504/amma/releases/download/android-latest/Amma.apk", r.DownloadUrl);
        Assert.Null(Amma.Api.Controllers.AppReleaseController.ParseVersionJson("not json", "x/y"));
    }

    [Fact]
    public void Release_without_version_is_ignored() =>
        Assert.Null(Amma.Api.Controllers.AppReleaseController.ParseRelease("""{"body":"old build","assets":[]}"""));

    [Fact]
    public async Task Signing_key_requires_a_valid_github_token()
    {
        await using var f = new AmmaFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("AppRelease:KeystoreBase64", "a2V5c3RvcmU=");
            b.UseSetting("AppRelease:KeystorePassword", "pw");
        });
        var c = f.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsync("/api/v1/ci/android-signing-key", null)).StatusCode);
        var forged = new HttpRequestMessage(HttpMethod.Post, "/api/v1/ci/android-signing-key");
        forged.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "eyJhbGciOiJSUzI1NiJ9.eyJyZXBvc2l0b3J5IjoicGFudGhlcjI1MDQvYW1tYSJ9.c2ln");
        var res = await c.SendAsync(forged);
        Assert.True(res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.InternalServerError, $"forged token got {res.StatusCode}");
        Assert.DoesNotContain("a2V5c3RvcmU=", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Refused_callers_never_cause_a_key_to_be_created()
    {
        await using var f = new AmmaFactory();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.CreateClient().PostAsync("/api/v1/ci/android-signing-key", null)).StatusCode);
        using var scope = f.Services.CreateScope();
        Assert.Empty(scope.ServiceProvider.GetRequiredService<Amma.Infrastructure.Persistence.AmmaDbContext>().AppSecrets);
    }
}

public class SharedRemindersTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static WebApplicationFactory<Program> Factory() => new AmmaFactory().WithWebHostBuilder(b =>
    {
        b.UseSetting("SignIn:Mode", "pin");
        b.UseSetting("SignIn:SharedAccount", "true");
        b.UseSetting("SignIn:SetupCode", "our-family-secret");
        b.UseSetting("Otp:AllowedDestinations:0", "9800000031");
        b.UseSetting("Otp:AllowedDestinations:1", "9800000032");
    });

    private static async Task<HttpClient> Person(WebApplicationFactory<Program> f, string phone, string pin, string name)
    {
        var c = f.CreateClient();
        var a = await (await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = phone, setupCode = "our-family-secret", pin, name })).Content.ReadFromJsonAsync<AuthResponse>(Json);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", a!.AccessToken);
        return c;
    }

    [Fact]
    public async Task Both_people_see_who_completed_a_reminder()
    {
        await using var f = Factory();
        var wife = await Person(f, "9800000031", "2468", "Priya");
        var husband = await Person(f, "9800000032", "1357", "Ravi");

        var reminders = (await wife.GetFromJsonAsync<List<ReminderDto>>("/api/v1/reminders", Json))!;
        Assert.Contains(reminders, r => r.Kind == Amma.Domain.Care.ReminderKind.Water && r.Times.Count >= 6);
        var tablet = await (await husband.PostAsJsonAsync("/api/v1/reminders", new { kind = "tablet", title = "Iron", note = "1 tablet after lunch", times = new[] { "14:00" } }, Json)).Content.ReadFromJsonAsync<ReminderDto>(Json);

        var water = reminders.First(r => r.Kind == Amma.Domain.Care.ReminderKind.Water);
        (await husband.PostAsJsonAsync($"/api/v1/reminders/{water.Id}/log", new { time = water.Times[0].ToString("HH:mm"), status = "done" }, Json)).EnsureSuccessStatusCode();
        (await wife.PostAsJsonAsync($"/api/v1/reminders/{tablet!.Id}/log", new { time = "14:00", status = "done" }, Json)).EnsureSuccessStatusCode();

        // Both phones see the same day, with names.
        foreach (var c in new[] { wife, husband })
        {
            var day = (await c.GetFromJsonAsync<DayDto>("/api/v1/reminders/day", Json))!;
            Assert.Equal(2, day.Done);
            Assert.Equal("Ravi", day.Items.First(i => i.ReminderId == water.Id && i.Time == water.Times[0]).ByName);
            Assert.Equal("Priya", day.Items.First(i => i.ReminderId == tablet.Id).ByName);
        }

        Assert.Equal("Ravi", (await husband.GetFromJsonAsync<PersonDto>("/api/v1/me/person", Json))!.Name);
    }

    [Fact]
    public async Task Starter_reminders_are_created_once_even_with_parallel_requests()
    {
        await using var f = Factory();
        var c = await Person(f, "9800000031", "2468", "Priya");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => i % 2 == 0 ? c.GetAsync("/api/v1/reminders") : c.GetAsync("/api/v1/reminders/day")));
        var list = (await c.GetFromJsonAsync<List<ReminderDto>>("/api/v1/reminders", Json))!;
        Assert.Equal(list.Count, list.Select(r => r.Title).Distinct().Count());
    }

    [Fact]
    public async Task Memories_keep_a_thumbnail_and_the_full_photo()
    {
        await using var f = Factory();
        var c = await Person(f, "9800000031", "2468", "Priya");
        var form = new MultipartFormDataContent();
        var img = new ByteArrayContent([0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3]);
        img.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(img, "photo", "p.jpg");
        form.Add(new StringContent("data:image/jpeg;base64,AAAA"), "thumbnail");
        form.Add(new StringContent("First scan day"), "caption");
        var m = await (await c.PostAsync("/api/v1/memories", form)).Content.ReadFromJsonAsync<MemoryDto>(Json);
        Assert.Equal("Priya", m!.ByName);
        Assert.Single((await c.GetFromJsonAsync<List<MemoryDto>>("/api/v1/memories", Json))!);
        Assert.Equal(7, (await c.GetByteArrayAsync($"/api/v1/memories/{m.Id}/photo")).Length);
        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/v1/memories/{m.Id}")).StatusCode);
    }

    [Fact]
    public async Task Weight_is_one_reading_per_day()
    {
        await using var f = Factory();
        var c = await Person(f, "9800000031", "2468", "Priya");
        await c.PostAsJsonAsync("/api/v1/health/weights", new { kg = 60.2 });
        await c.PostAsJsonAsync("/api/v1/health/weights", new { kg = 60.5 });
        await c.PostAsJsonAsync("/api/v1/health/weights", new { kg = 60.1, date = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(5.5)).AddDays(-1) });
        var h = (await c.GetFromJsonAsync<HealthSummaryDto>("/api/v1/health/summary", Json))!;
        Assert.Equal(2, h.Weights.Count);
        Assert.Equal(60.5m, h.LatestWeight!.Kg);
    }
}

/// <summary>Stands in for Google's OAuth and Drive APIs.</summary>
public class FakeGoogle : HttpMessageHandler
{
    public readonly Dictionary<string, byte[]> Files = new();
    public int Folders;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        var u = req.RequestUri!;
        HttpResponseMessage Json(string s) => new(HttpStatusCode.OK) { Content = new StringContent(s, System.Text.Encoding.UTF8, "application/json") };
        if (u.Host == "oauth2.googleapis.com")
        {
            var form = await req.Content!.ReadAsStringAsync(ct);
            Assert.Contains("client_secret=s3cret-value-123", form);
            return Json("""{"access_token":"at","expires_in":3599,"refresh_token":"rt"}""");
        }
        Assert.Equal("Bearer at", req.Headers.Authorization?.ToString());
        if (u.AbsolutePath == "/drive/v3/about") return Json("""{"user":{"emailAddress":"family@example.com"}}""");
        if (u.AbsolutePath == "/drive/v3/files" && req.Method == HttpMethod.Post) { Folders++; return Json("""{"id":"folder1"}"""); }
        if (u.AbsolutePath == "/upload/drive/v3/files")
        {
            var parts = ((MultipartContent)req.Content!).ToList();
            Assert.Contains("folder1", await parts[0].ReadAsStringAsync(ct));
            var id = "f" + (Files.Count + 1);
            Files[id] = await parts[1].ReadAsByteArrayAsync(ct);
            return Json($$"""{"id":"{{id}}"}""");
        }
        var fileId = u.AbsolutePath.Split('/').Last();
        if (req.Method == HttpMethod.Get && Files.TryGetValue(fileId, out var bytes)) return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        if (req.Method == HttpMethod.Delete) { Files.Remove(fileId); return new HttpResponseMessage(HttpStatusCode.NoContent); }
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

public class GoogleDriveTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    private static MultipartFormDataContent Photo(byte[] bytes, string caption)
    {
        var form = new MultipartFormDataContent();
        var img = new ByteArrayContent(bytes);
        img.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(img, "photo", "p.jpg");
        form.Add(new StringContent("data:image/jpeg;base64,AAAA"), "thumbnail");
        form.Add(new StringContent(caption), "caption");
        return form;
    }

    [Fact]
    public async Task Photos_go_to_google_drive_once_connected()
    {
        var google = new FakeGoogle();
        await using var f = new AmmaFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("SignIn:Mode", "pin"); b.UseSetting("SignIn:SharedAccount", "true"); b.UseSetting("SignIn:SetupCode", "our-family-secret");
            b.UseSetting("Otp:AllowedDestinations:0", "9800000041");
            b.UseSetting("App:PublicUrl", "https://amma.example.com");
            b.ConfigureServices(s => s.AddHttpClient("google").ConfigurePrimaryHttpMessageHandler(() => google));
        });
        var c = f.CreateClient();
        var a = await (await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = "9800000041", setupCode = "our-family-secret", pin = "2468", name = "Priya" })).Content.ReadFromJsonAsync<AuthResponse>(Json);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", a!.AccessToken);

        // A photo saved before Drive is connected stays on the server.
        (await c.PostAsync("/api/v1/memories", Photo([1, 2, 3], "before"))).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await c.PutAsJsonAsync("/api/v1/drive/config", new { clientId = "nope", clientSecret = "s3cret-value-123" })).StatusCode);
        (await c.PutAsJsonAsync("/api/v1/drive/config", new { clientId = "123-abc.apps.googleusercontent.com", clientSecret = "s3cret-value-123" })).EnsureSuccessStatusCode();
        var url = (await c.GetFromJsonAsync<JsonElement>("/api/v1/drive/connect-url")).GetProperty("url").GetString()!;
        Assert.Contains("scope=" + Uri.EscapeDataString("https://www.googleapis.com/auth/drive.file"), url);
        Assert.Contains(Uri.EscapeDataString("https://amma.example.com/api/v1/drive/callback"), url);
        var state = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query)["state"]!;

        // A forged state is refused; the real one connects.
        var bad = await f.CreateClient().GetStringAsync($"/api/v1/drive/callback?code=x&state={Uri.EscapeDataString(state[..^2] + "zz")}");
        Assert.Contains("expired", bad);
        var page = await f.CreateClient().GetStringAsync($"/api/v1/drive/callback?code=abc&state={Uri.EscapeDataString(state)}");
        Assert.Contains("Google Drive connected", page);
        var st = (await c.GetFromJsonAsync<Amma.Api.Controllers.DriveStatus>("/api/v1/drive", Json))!;
        Assert.True(st.Connected);
        Assert.Equal("family@example.com", st.Email);
        Assert.Equal(1, st.PhotosOnServer);

        // New photos go to Drive and load back from it.
        var m = await (await c.PostAsync("/api/v1/memories", Photo([9, 9, 9, 9], "after"))).Content.ReadFromJsonAsync<MemoryDto>(Json);
        Assert.Single(google.Files);
        Assert.Equal(new byte[] { 9, 9, 9, 9 }, await c.GetByteArrayAsync($"/api/v1/memories/{m!.Id}/photo"));

        // Existing server photos can be moved.
        var moved = await (await c.PostAsync("/api/v1/drive/move-existing", null)).Content.ReadFromJsonAsync<Amma.Api.Controllers.MoveResult>(Json);
        Assert.Equal(1, moved!.Moved);
        Assert.Equal(0, moved.Remaining);
        Assert.Equal(2, google.Files.Count);
        Assert.Equal(1, google.Folders);

        Assert.Equal(HttpStatusCode.NoContent, (await c.DeleteAsync($"/api/v1/memories/{m.Id}")).StatusCode);
        Assert.Single(google.Files);
    }
}

public class ResetTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) } };

    [Fact]
    public async Task Reset_all_clears_data_but_keeps_account_and_photos_unless_asked()
    {
        await using var f = new AmmaFactory().WithWebHostBuilder(b =>
        {
            b.UseSetting("SignIn:Mode", "pin"); b.UseSetting("SignIn:SharedAccount", "true"); b.UseSetting("SignIn:SetupCode", "our-family-secret");
            b.UseSetting("Otp:AllowedDestinations:0", "9800000051");
        });
        var c = f.CreateClient();
        var a = await (await c.PostAsJsonAsync("/api/v1/auth/pin/setup", new { destination = "9800000051", setupCode = "our-family-secret", pin = "2468", name = "Priya" })).Content.ReadFromJsonAsync<AuthResponse>(Json);
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", a!.AccessToken);
        (await c.PutAsJsonAsync("/api/v1/pregnancy", new { lmp = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-150), datingMethod = "lmp" }, Json)).EnsureSuccessStatusCode();

        var water = (await c.GetFromJsonAsync<List<ReminderDto>>("/api/v1/reminders", Json))!.First(r => r.Kind == Amma.Domain.Care.ReminderKind.Water);
        await c.PutAsJsonAsync($"/api/v1/reminders/{water.Id}", new { kind = "water", title = "Water", times = new[] { "10:00" } }, Json);
        await c.PostAsJsonAsync($"/api/v1/reminders/{water.Id}/log", new { time = "10:00", status = "done" }, Json);
        await c.PostAsJsonAsync("/api/v1/health/weights", new { kg = 60 });
        await c.PostAsJsonAsync("/api/v1/appointments", new { title = "Scan", date = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3), time = "10:00" }, Json);
        var form = new MultipartFormDataContent();
        var img = new ByteArrayContent([0xFF, 0xD8, 1]); img.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        form.Add(img, "photo", "p.jpg"); form.Add(new StringContent("data:image/jpeg;base64,AA"), "thumbnail");
        (await c.PostAsync("/api/v1/memories", form)).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync("/api/v1/me/reset", new { photos = false })).StatusCode);

        var day = (await c.GetFromJsonAsync<DayDto>("/api/v1/reminders/day", Json))!;
        Assert.Equal(0, day.Done);
        Assert.Equal(8, (await c.GetFromJsonAsync<List<ReminderDto>>("/api/v1/reminders", Json))!.First(r => r.Kind == Amma.Domain.Care.ReminderKind.Water).Times.Count); // starter list again
        Assert.Empty((await c.GetFromJsonAsync<HealthSummaryDto>("/api/v1/health/summary", Json))!.Weights);
        Assert.Equal("[]", await c.GetStringAsync("/api/v1/appointments"));
        Assert.Single((await c.GetFromJsonAsync<List<MemoryDto>>("/api/v1/memories", Json))!);
        (await c.GetAsync("/api/v1/pregnancy")).EnsureSuccessStatusCode();
        (await f.CreateClient().PostAsJsonAsync("/api/v1/auth/pin/login", new { destination = "9800000051", pin = "2468" })).EnsureSuccessStatusCode();

        await c.PostAsJsonAsync("/api/v1/me/reset", new { photos = true });
        Assert.Empty((await c.GetFromJsonAsync<List<MemoryDto>>("/api/v1/memories", Json))!);
    }
}
