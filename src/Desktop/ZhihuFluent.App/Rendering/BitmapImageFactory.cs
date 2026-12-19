using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace ZhihuFluent.App.Rendering;

internal static class BitmapImageFactory
{
    public static async Task<BitmapImage> FromBytesAsync(byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
        }
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }
}
