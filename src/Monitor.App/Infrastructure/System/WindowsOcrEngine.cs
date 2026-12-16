using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace Monitor.App.Infrastructure.System;

internal static class WindowsOcrEngine
{
    private const int MaxDimension = 2500;
    private const int Bgra8 = 87;
    private const int ChangedApartmentMode = unchecked((int)0x80010106);

    public static Bitmap Upscale2x(Bitmap source)
    {
        double scale = Math.Min(2, (double)MaxDimension / Math.Max(source.Width, source.Height));
        var bitmap = new Bitmap(Math.Max(1, (int)(source.Width * scale)),
            Math.Max(1, (int)(source.Height * scale)), PixelFormat.Format32bppArgb);
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            graphics.DrawImage(source, new Rectangle(0, 0, bitmap.Width, bitmap.Height));
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    public static IReadOnlyList<string>? RecognizeLines(Bitmap bitmap)
    {
        bool initialized = false;
        try
        {
            int hr = RoInitialize(1); // RO_INIT_MULTITHREADED
            if (hr != ChangedApartmentMode) Check(hr);
            initialized = hr >= 0;

            using var engineFactory = Factory("Windows.Media.Ocr.OcrEngine", "5bffa85a-3384-3540-9940-699120d428a8");
            Check(Method<GetPointer>(engineFactory.Value, 10)(engineFactory.Value, out var profileEngine));
            using var engine = new ComReference(profileEngine != IntPtr.Zero ? profileEngine : CreateFallbackEngine(engineFactory.Value));
            if (engine.Value == IntPtr.Zero) return null;

            var pixels = new byte[checked(bitmap.Width * 4 * bitmap.Height)];
            var rectangle = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
            var data = bitmap.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            try
            {
                int rowBytes = bitmap.Width * 4;
                for (int y = 0; y < bitmap.Height; y++)
                    Marshal.Copy(data.Scan0 + y * data.Stride, pixels, y * rowBytes, rowBytes);
            }
            finally { bitmap.UnlockBits(data); }

            using var bufferFactory = Factory("Windows.Security.Cryptography.CryptographicBuffer", "320b7e22-3cb0-4cdf-8663-1d28910065eb");
            Check(Method<CreateBuffer>(bufferFactory.Value, 9)(bufferFactory.Value, pixels.Length, pixels, out var bufferPtr));
            using var buffer = new ComReference(bufferPtr);
            using var bitmapFactory = Factory("Windows.Graphics.Imaging.SoftwareBitmap", "df0385db-672f-4a9d-806e-c2442f343e86");
            Check(Method<CreateBitmap>(bitmapFactory.Value, 9)(bitmapFactory.Value, buffer.Value,
                Bgra8, bitmap.Width, bitmap.Height, out var bitmapPtr));
            using var softwareBitmap = new ComReference(bitmapPtr);

            Check(Method<WithPointer>(engine.Value, 6)(engine.Value, softwareBitmap.Value, out var operationPtr));
            using var operation = new ComReference(operationPtr);
            var asyncInfoId = new Guid("00000036-0000-0000-c000-000000000046");
            Check(Marshal.QueryInterface(operation.Value, ref asyncInfoId, out var infoPtr));
            using var info = new ComReference(infoPtr);
            var getStatus = Method<GetInt>(info.Value, 7);
            long started = Stopwatch.GetTimestamp();
            while (true)
            {
                Check(getStatus(info.Value, out int status));
                if (status == 1) break; // Completed
                if (status != 0) return null;
                if (Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(3))
                {
                    Method<NoArguments>(info.Value, 9)(info.Value); // Cancel
                    return null;
                }
                Thread.Sleep(10);
            }

            Check(Method<GetPointer>(operation.Value, 8)(operation.Value, out var resultPtr));
            using var result = new ComReference(resultPtr);
            Check(Method<GetPointer>(result.Value, 6)(result.Value, out var linesPtr));
            using var lines = new ComReference(linesPtr);
            Check(Method<GetInt>(lines.Value, 7)(lines.Value, out int count));
            var output = new List<string>(count);
            var getLine = Method<GetAt>(lines.Value, 6);
            for (int index = 0; index < count; index++)
            {
                Check(getLine(lines.Value, index, out var linePtr));
                using var line = new ComReference(linePtr);
                Check(Method<GetPointer>(line.Value, 7)(line.Value, out var text));
                try
                {
                    var chars = WindowsGetStringRawBuffer(text, out int length);
                    output.Add(Marshal.PtrToStringUni(chars, length) ?? "");
                }
                finally { WindowsDeleteString(text); }
            }
            return output;
        }
        catch (Exception)
        {
            // Optional desktop evidence. Callers rate-limit logging of failed captures/OCR.
            return null;
        }
        finally
        {
            if (initialized) RoUninitialize();
        }
    }

    private static IntPtr CreateFallbackEngine(IntPtr engineFactory)
    {
        using var languageFactory = Factory("Windows.Globalization.Language", "9b0252ac-0c27-44f8-b792-9793fb66c63e");
        foreach (var tag in new[] { "zh-Hans-CN", "en-US" })
        {
            Check(WindowsCreateString(tag, tag.Length, out var tagString));
            try
            {
                Check(Method<WithPointer>(languageFactory.Value, 6)(languageFactory.Value, tagString, out var languagePtr));
                using var language = new ComReference(languagePtr);
                Check(Method<WithPointer>(engineFactory, 9)(engineFactory, language.Value, out var engine));
                if (engine != IntPtr.Zero) return engine;
            }
            finally { WindowsDeleteString(tagString); }
        }
        return IntPtr.Zero;
    }

    private static ComReference Factory(string className, string interfaceId)
    {
        Check(WindowsCreateString(className, className.Length, out var name));
        try
        {
            var iid = new Guid(interfaceId);
            Check(RoGetActivationFactory(name, ref iid, out var factory));
            return new ComReference(factory);
        }
        finally { WindowsDeleteString(name); }
    }

    // WinRT interfaces start with the six IInspectable methods. Slots above follow
    // the SDK ABI for IOcrEngine*, ISoftwareBitmapStatics, IAsyncOperation and IVectorView.
    private static T Method<T>(IntPtr instance, int slot) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(Marshal.ReadIntPtr(Marshal.ReadIntPtr(instance), slot * IntPtr.Size));

    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    private sealed class ComReference(IntPtr value) : IDisposable
    {
        public IntPtr Value { get; } = value;
        public void Dispose() { if (Value != IntPtr.Zero) Marshal.Release(Value); }
    }

    private delegate int NoArguments(IntPtr self);
    private delegate int GetPointer(IntPtr self, out IntPtr value);
    private delegate int GetInt(IntPtr self, out int value);
    private delegate int GetAt(IntPtr self, int index, out IntPtr value);
    private delegate int WithPointer(IntPtr self, IntPtr input, out IntPtr value);
    private delegate int CreateBuffer(IntPtr self, int length, [In] byte[] data, out IntPtr buffer);
    private delegate int CreateBitmap(IntPtr self, IntPtr buffer, int format, int width, int height, out IntPtr bitmap);

    [DllImport("combase.dll")] private static extern int RoInitialize(uint initType);
    [DllImport("combase.dll")] private static extern void RoUninitialize();
    [DllImport("combase.dll")] private static extern int RoGetActivationFactory(IntPtr className, ref Guid iid, out IntPtr factory);
    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string source, int length, out IntPtr value);
    [DllImport("combase.dll")] private static extern int WindowsDeleteString(IntPtr value);
    [DllImport("combase.dll")] private static extern IntPtr WindowsGetStringRawBuffer(IntPtr value, out int length);
}
