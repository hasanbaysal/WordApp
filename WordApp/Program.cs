using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using WordApp.Data;
using WordApp.Models;
using WordApp.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllersWithViews();

builder.Services.AddSingleton<IJwtTokenService, JwtTokenService>();
builder.Services.AddScoped<IStickyNoteService, StickyNoteService>();
builder.Services.AddScoped<IAiSettingsService, AiSettingsService>();
builder.Services.AddScoped<IDeepSeekService, DeepSeekService>();
builder.Services.AddHttpClient("DeepSeek", client =>
{
    client.Timeout = TimeSpan.FromMinutes(3);
});
builder.Services.AddSingleton<AiBatchWorkerService>();
builder.Services.AddSingleton<IAiBatchQueue>(sp => sp.GetRequiredService<AiBatchWorkerService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<AiBatchWorkerService>());
builder.Services.AddHostedService<NotificationService>();

var useInMemoryDb = builder.Environment.IsDevelopment()
    && builder.Configuration.GetValue<bool>("DevSettings:UseInMemoryDatabase");

// Register DbContext (InMemory in Development when enabled, PostgreSQL otherwise)
builder.Services.AddDbContext<ApplicationDbContext>(options =>
{
    if (useInMemoryDb)
    {
        options.UseInMemoryDatabase("WordAppDevDb");
    }
    else
    {
        options.UseNpgsql(builder.Configuration.GetConnectionString("DefaultConnection"));
    }

    options.LogTo(Console.WriteLine, LogLevel.Warning);
});

// Persist Data Protection keys so auth cookies survive Docker rebuilds/redeployments
var dataProtection = builder.Services.AddDataProtection()
    .SetApplicationName("WordApp");

var dpKeyDir = builder.Configuration["DataProtection:KeyDirectory"];
if (!string.IsNullOrWhiteSpace(dpKeyDir))
{
    Directory.CreateDirectory(dpKeyDir);
    dataProtection.PersistKeysToFileSystem(new DirectoryInfo(dpKeyDir));
}

// Configure Cookie (Web UI) + JWT Bearer (Desktop Sync API) Authentication
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/Login";
        options.ExpireTimeSpan = TimeSpan.FromDays(10); // Persistent login: 10 days
        options.SlidingExpiration = true; // Sliding expiration: refreshed on every visit
    })
    .AddScheme<AuthenticationSchemeOptions, JwtBearerAuthenticationHandler>(
        JwtBearerAuthenticationHandler.SchemeName,
        _ => { });

// Configure Session (for CAPTCHA and 2FA)
builder.Services.AddSession(options =>
    {
        options.IdleTimeout = TimeSpan.FromMinutes(10);
        options.Cookie.HttpOnly = true;
        options.Cookie.IsEssential = true;
    });

var app = builder.Build();

// Automatically apply migrations and seed data on startup
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    try
    {
        var context = services.GetRequiredService<ApplicationDbContext>();
        var logger = services.GetRequiredService<ILogger<Program>>();

        if (context.Database.IsNpgsql())
        {
            // Ensure existing tables created while Migrations/ was excluded from Docker builds
            // are registered in __EFMigrationsHistory before running Migrate().
            context.Database.ExecuteSqlRaw(@"
                CREATE TABLE IF NOT EXISTS ""__EFMigrationsHistory"" (
                    ""MigrationId"" character varying(150) NOT NULL,
                    ""ProductVersion"" character varying(32) NOT NULL,
                    CONSTRAINT ""PK___EFMigrationsHistory"" PRIMARY KEY (""MigrationId"")
                );

                DO $$
                BEGIN
                    IF to_regclass('public.words') IS NOT NULL THEN
                        INSERT INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
                        VALUES ('20260629214008_firs', '10.0.9')
                        ON CONFLICT (""MigrationId"") DO NOTHING;
                    END IF;

                    IF to_regclass('public.stories') IS NOT NULL THEN
                        INSERT INTO ""__EFMigrationsHistory"" (""MigrationId"", ""ProductVersion"")
                        VALUES ('20261107083000_AddStoriesTable', '10.0.9')
                        ON CONFLICT (""MigrationId"") DO NOTHING;
                    END IF;
                END $$;
            ");

            context.Database.Migrate();
        }
        else
        {
            context.Database.EnsureCreated();
            logger.LogInformation("Development InMemory database initialized (data is temporary and resets on restart).");
        }

        var adminSettings = builder.Configuration.GetSection("AdminSettings");
        var username = adminSettings["Username"] ?? "admin";
        var password = adminSettings["Password"] ?? "WordAppSecure2026!";
        var email = adminSettings["Email"] ?? "your-yandex-email@yandex.com";

        var existingAdmin = context.Users.FirstOrDefault(u => u.Username == username);
        if (existingAdmin == null)
        {
            var hasher = new Microsoft.AspNetCore.Identity.PasswordHasher<User>();
            var user = new User { Username = username, Email = email };
            user.PasswordHash = hasher.HashPassword(user, password);
            context.Users.Add(user);
            context.SaveChanges();
        }
        else if (string.IsNullOrEmpty(existingAdmin.Email))
        {
            existingAdmin.Email = email;
            context.SaveChanges();
        }

        if (app.Environment.IsDevelopment() && builder.Configuration.GetValue<bool>("DevSettings:SeedSampleData"))
        {
            DevDataSeeder.Seed(context);
            logger.LogInformation("Development sample words, stories, and grammar notes seeded.");
        }

        // Ensure default AI word-note system prompt (from promt.md) is saved in SystemSettings
        var aiSettingsService = services.GetRequiredService<IAiSettingsService>();
        aiSettingsService.EnsureDefaultPromptSeededAsync().GetAwaiter().GetResult();
    }
    catch (Exception ex)
    {
        var logger = services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "An error occurred during database migration/seeding.");
    }
}

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
    app.UseHttpsRedirection();
}

// MapStaticAssets is used in newer templates to serve web assets. Let's make sure UseStaticFiles is also supported or used.
app.UseStaticFiles();

app.UseRouting();

app.UseSession(); // Enable session before authentication

app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Words}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run();
