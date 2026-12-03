using PortAudioSharp;

namespace Corvus.Audio;

/// <summary>
/// Controla a inicialização e finalização global do PortAudio por contagem de referências,
/// evitando que parar um serviço (ex: teste de microfone ou nota de voz) encerre streams
/// ativos de outros serviços (ex: chamada de voz em andamento).
/// </summary>
public static class PortAudioLifecycle
{
    private static readonly object Gate = new();
    private static int _refCount;

    public static int ActiveCount
    {
        get
        {
            lock (Gate)
            {
                return _refCount;
            }
        }
    }

    public static void Acquire()
    {
        lock (Gate)
        {
            if (_refCount == 0)
            {
                PortAudio.Initialize();
            }

            _refCount++;
        }
    }

    public static void Release()
    {
        lock (Gate)
        {
            if (_refCount <= 0)
            {
                return;
            }

            _refCount--;
            if (_refCount == 0)
            {
                try
                {
                    PortAudio.Terminate();
                }
                catch
                {
                }
            }
        }
    }
}
