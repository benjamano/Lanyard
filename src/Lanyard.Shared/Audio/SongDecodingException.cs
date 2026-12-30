namespace Lanyard.Shared.Audio;

/// <summary>The song itself couldn't be read or decoded, as opposed to the sound card not taking it.</summary>
public sealed class SongDecodingException(string message, Exception? innerException = null) : Exception(message, innerException);
