using FunAndChecks.Application.Backups;
using FunAndChecks.Application.Common;
using FunAndChecks.Application.Common.Interfaces;
using FunAndChecks.Application.Notifications;
using FunAndChecks.Application.Profiles;
using FunAndChecks.Infrastructure.Backup;
using FunAndChecks.Infrastructure.Caching;
using FunAndChecks.Infrastructure.Email;
using FunAndChecks.Infrastructure.Files;
using FunAndChecks.Infrastructure.Identity;
using FunAndChecks.Infrastructure.Notifications;
using FunAndChecks.Infrastructure.Persistence;
using FunAndChecks.Infrastructure.Persistence.Seeding;
using FunAndChecks.Infrastructure.Workers;
using FunAndChecks.Infrastructure.Profiles;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace FunAndChecks.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<ApplicationDbContext>(options =>
            options.UseNpgsql(configuration.GetConnectionString("DefaultConnection")));

        services.AddScoped<IApplicationDbContext>(sp => sp.GetRequiredService<ApplicationDbContext>());

        services.AddIdentityCore<ApplicationUser>(options =>
            {
                options.Password.RequireDigit = false;
                options.Password.RequireLowercase = false;
                options.Password.RequireUppercase = false;
                options.Password.RequireNonAlphanumeric = false;
                options.Password.RequiredLength = 6;

                // Логин — это email; он должен быть уникальным и обязательно подтверждённым.
                options.User.RequireUniqueEmail = true;
                options.SignIn.RequireConfirmedEmail = true;
                options.Tokens.PasswordResetTokenProvider = TokenOptions.DefaultEmailProvider;

                // Защита от перебора пароля.
                options.Lockout.AllowedForNewUsers = true;
                options.Lockout.MaxFailedAccessAttempts = 10;
                options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
            })
            .AddRoles<ApplicationRole>()
            .AddEntityFrameworkStores<ApplicationDbContext>()
            // Провайдер «Email» выдаёт GUID-коды подтверждения почты и сброса
            // пароля со сроком жизни 10 минут и лимитом 3 попытки (см. EmailCodeTokenProvider) — без DataProtection.
            .AddTokenProvider<EmailCodeTokenProvider>(TokenOptions.DefaultEmailProvider);

        services.AddScoped<IIdentityService, IdentityService>();
        services.AddScoped<ITokenService, TokenService>();
        services.AddScoped<IRefreshTokenService, RefreshTokenService>();

        services.Configure<JwtOptions>(configuration.GetSection(JwtOptions.SectionName));
        services.Configure<SmtpOptions>(configuration.GetSection(SmtpOptions.SectionName));
        services.Configure<BackupOptions>(configuration.GetSection(BackupOptions.SectionName));
        services.Configure<ProfileMediaOptions>(configuration.GetSection("ProfileMedia"));
        services.Configure<WebPushOptions>(configuration.GetSection(WebPushOptions.SectionName));
        services.AddOptions<EmailCodeTokenProviderOptions>();

        services.AddScoped<IEmailSender, SmtpEmailSender>();
        services.AddSingleton<IWebPushSender, WebPushSender>();
        services.AddScoped<IDatabaseBackupService, PgDumpBackupService>();
        services.AddSingleton<IBackupDownloadLinks, HmacBackupDownloadLinks>();
        services.AddSingleton<MaintenanceModeState>();
        services.AddSingleton<IDatabaseRestoreTarget, PostgresRestoreTarget>();
        services.AddSingleton<IDatabaseRestoreService, DatabaseRestoreService>();
        services.AddSingleton<FfmpegProfileMediaProcessor>();
        services.AddSingleton<IProfileMediaProcessor>(sp => sp.GetRequiredService<FfmpegProfileMediaProcessor>());
        services.AddHostedService<MediaSessionCleanupService>();

        services.Configure<AttachmentStorageOptions>(configuration.GetSection(AttachmentStorageOptions.SectionName));
        services.AddSingleton<IFileStorage, LocalDiskFileStorage>();
        services.AddSingleton<IAttachmentUrlSigner, HmacAttachmentUrlSigner>();
        services.AddHostedService<AttachmentCleanupService>();

        services.AddSingleton<IQueueDetailsCache>(_ => new QueueDetailsCacheService());
        services.AddSingleton<IResultsCacheService, ResultsCacheService>();
        services.AddMemoryCache();
        services.AddSingleton<IEmailThrottle, EmailThrottle>();

        // Фоновая очистка неподтверждённых аккаунтов.
        services.AddHostedService<UnconfirmedAccountCleanupService>();
        // Просроченные refresh-токены и лишние уведомления.
        services.AddSingleton<NotificationDeliveryQueue>();
        services.AddScoped<NotificationService>();
        services.AddHostedService<NotificationDeliveryService>();
        services.AddHostedService<RetentionCleanupService>();

        services.AddScoped<DataSeeder>();

        return services;
    }
}
