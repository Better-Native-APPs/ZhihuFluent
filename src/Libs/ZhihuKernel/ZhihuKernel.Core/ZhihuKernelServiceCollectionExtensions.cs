using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ZhihuKernel.Abstractions.Services;
using ZhihuKernel.Core.Auth;
using ZhihuKernel.Core.Http;
using ZhihuKernel.Core.Parsing;
using ZhihuKernel.Core.Services;
using ZhihuKernel.Core.Signing;
using ZhihuKernel.Core.Storage;

namespace ZhihuKernel.Core;

public static class ZhihuKernelServiceCollectionExtensions
{
    public static IServiceCollection AddZhihuKernel(this IServiceCollection services)
    {
        services.TryAddSingleton<ZhihuZse96Signer>();
        services.TryAddSingleton<ZhihuHttpSession>(_ => new ZhihuHttpSession());
        services.TryAddSingleton<IZhihuCookieStore>(_ => new DpapiZhihuCookieStore());
        services.TryAddSingleton<IZhihuDocumentParser, ZhihuHtmlDocumentParser>();
        services.TryAddSingleton<IZhihuAuthService>(provider => new ZhihuAuthService(
            provider.GetRequiredService<ZhihuHttpSession>(), provider.GetRequiredService<IZhihuCookieStore>(),
            signer: provider.GetRequiredService<ZhihuZse96Signer>()));
        services.TryAddSingleton<IZhihuFeedService, ZhihuFeedService>();
        services.TryAddSingleton<IZhihuHotService, ZhihuHotService>();
        services.TryAddSingleton<IZhihuContentService, ZhihuContentService>();
        services.TryAddSingleton<IZhihuCommentService, ZhihuCommentService>();
        services.TryAddSingleton<IZhihuSearchService, ZhihuSearchService>();
        services.TryAddSingleton<IZhihuCollectionService, ZhihuCollectionService>();
        services.TryAddSingleton<IZhihuNotificationService, ZhihuNotificationService>();
        services.TryAddSingleton<IZhihuClient, ZhihuClient>();
        return services;
    }
}
