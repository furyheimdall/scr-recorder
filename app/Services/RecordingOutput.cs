using System;
using System.Diagnostics;
using System.IO;

namespace ScrRecorder.Services;

internal static class RecordingOutput
{
    // staged is complete and on the destination volume. Never replace a user's file.
    internal static string Publish(string staged, string requested)
    {
        string destination = requested;
        for (int i = 2; ; i++)
        {
            try
            {
                try { File.Move(staged, destination, overwrite: false); }
                catch (IOException error) when (IsSharingViolation(error) && !File.Exists(destination))
                {
                    // A scanner may allow reads but deny renames. Keep the output exclusive until complete.
                    using var input = File.OpenRead(staged);
                    var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    try { using (output) input.CopyTo(output); }
                    catch { DeleteTemporary(destination); throw; }
                }
                return destination;
            }
            catch (IOException error) when ((error.HResult & 0xffff) is 80 or 183 || IsSharingViolation(error) && File.Exists(destination))
            {
                destination = Path.Combine(Path.GetDirectoryName(requested)!, $"{Path.GetFileNameWithoutExtension(requested)}-{i}.mp4");
            }
        }
    }

    private static bool IsSharingViolation(IOException error) => (error.HResult & 0xffff) is 32 or 33;

    internal static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Debug.WriteLine(error); }
    }
}
