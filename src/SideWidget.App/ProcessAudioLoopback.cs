using System.Runtime.InteropServices;

namespace SideWidget.App;

public static class ProcessAudioLoopback
{
    // The sample format used by the virtual WASAPI process-loopback endpoint.
    internal static nint CreatePcmFormat()
    {
        byte[] pcm = [1, 0, 2, 0, 0x44, 0xac, 0, 0, 0x10, 0xb1, 2, 0, 4, 0, 16, 0, 0, 0];
        var format = Marshal.AllocCoTaskMem(pcm.Length);
        Marshal.Copy(pcm, 0, format, pcm.Length);
        return format;
    }

    internal static object Activate(uint processId, Guid audioClient, CancellationToken token)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 20348)) throw new NotSupportedException();
        token.ThrowIfCancellationRequested();
        var completion = new ActivationCompletion();
        var data = Marshal.AllocCoTaskMem(12);
        try
        {
            Marshal.WriteInt32(data, 0, 1); // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
            Marshal.WriteInt32(data, 4, checked((int)processId));
            Marshal.WriteInt32(data, 8, 0); // PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
            var parameters = new ActivationVariant { Type = 65, Length = 12, Data = data }; // VT_BLOB
            CoreAudioInterop.Check(ActivateAudioInterfaceAsync("VAD\\Process_Loopback", ref audioClient, ref parameters, completion, out var operation));
            try { return completion.Result.Task.WaitAsync(TimeSpan.FromSeconds(4), token).GetAwaiter().GetResult(); }
            catch
            {
                if (!completion.Result.TrySetCanceled() && completion.Result.Task.IsCompletedSuccessfully)
                    CoreAudioInterop.Release(completion.Result.Task.Result);
                throw;
            }
            finally { CoreAudioInterop.Release(operation); }
        }
        finally { Marshal.FreeCoTaskMem(data); }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct ActivationVariant
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public uint Length;
        [FieldOffset(16)] public nint Data;
    }

    [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int ActivateAudioInterfaceAsync(string device, ref Guid iid, ref ActivationVariant parameters,
        [MarshalAs(UnmanagedType.Interface)] IActivationCompletion completion, out IActivationOperation operation);

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivationOperation
    {
        [PreserveSig] int GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object value);
    }

    // The CLR exposes these public interfaces to WASAPI through the callback's COM wrapper.
    [ComVisible(true), Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IActivationCompletion
    {
        [PreserveSig] int ActivateCompleted(IActivationOperation operation);
    }

    [ComVisible(true), Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IAgileObject { }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    public sealed class ActivationCompletion : IActivationCompletion, IAgileObject
    {
        internal TaskCompletionSource<object> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int ActivateCompleted(IActivationOperation operation)
        {
            object? value = null;
            try
            {
                CoreAudioInterop.Check(operation.GetActivateResult(out var result, out value));
                CoreAudioInterop.Check(result);
                if (Result.TrySetResult(value)) value = null; // The capture worker owns the client now.
            }
            catch (Exception ex) { Result.TrySetException(ex); }
            finally { CoreAudioInterop.Release(value); }
            return 0;
        }
    }
}
