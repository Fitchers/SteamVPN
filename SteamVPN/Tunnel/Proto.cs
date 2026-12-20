using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace SteamVPN.Tunnel;

/// <summary>
/// Протокол туннеля поверх одного Steam-соединения. Каждое сообщение: [тип u8][поля…].
/// TCP-соединения клиента мультиплексируются потоками (sid), у каждого потока своё окно (flow control),
/// UDP-датаграммы идут ненадёжными сообщениями.
/// </summary>
internal static class Proto
{
    /// <summary>2 — вход по билету Steam (Steam не отдаёт программе SteamID подключившегося).</summary>
    public const byte Version = 2;

    // Клиент → выход
    public const byte Hello = 0x10;   // [ver u8][желаемая скорость, байт/с u32]
    public const byte Open = 0x01;    // [sid u32][addr]
    // Выход → клиент
    public const byte Welcome = 0x11; // [ver u8][скорость, байт/с u32]
    public const byte Opened = 0x08;  // [sid u32][код ответа SOCKS5 u8] 0 — успех
    // Обе стороны
    public const byte Data = 0x02;    // [sid u32][данные]
    public const byte Fin = 0x03;     // [sid u32] — «больше не пишу» (полузакрытие)
    public const byte Rst = 0x04;     // [sid u32] — оборвать поток
    public const byte Ack = 0x05;     // [sid u32][байт u32] — вернуть окно отправителю
    public const byte Udp = 0x06;     // [assoc u32][addr][датаграмма]
    public const byte UdpClose = 0x07;// [assoc u32]

    // Вход: Hello = [0x10][ver][скорость u32][мой SteamID u64][длина билета u16][билет Steam]
    public const byte Denied = 0x12;  // [код u8] — выход отказал, дальше соединение закрывается
    public const byte DenyNotSharing = 1, DenyNotAllowed = 2, DenyAuthFailed = 3, DenyOldVersion = 4;

    // Присутствие: клиент сообщает, кто он: [0x20][ver][SteamID u64]; ответ: [ver][раздаём ли][разрешено ли ему]
    public const byte PresenceClaim = 0x20;

    /// <summary>Окно потока: столько байт можно отправить без подтверждения.</summary>
    public const int Window = 4 * 1024 * 1024;
    /// <summary>Размер куска данных в одном сообщении.</summary>
    public const int Chunk = 32 * 1024;
    /// <summary>Подтверждаем получение, когда накопилось столько байт.</summary>
    public const int AckEvery = 64 * 1024;

    // Коды ответов SOCKS5
    public const byte RepOk = 0x00, RepFail = 0x01, RepNotAllowed = 0x02, RepNetUnreachable = 0x03,
        RepHostUnreachable = 0x04, RepRefused = 0x05, RepTtl = 0x06, RepCmdNotSupported = 0x07, RepAddrNotSupported = 0x08;

    public static byte[] Frame(byte type, uint id, ReadOnlySpan<byte> tail = default)
    {
        var b = new byte[5 + tail.Length];
        b[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), id);
        tail.CopyTo(b.AsSpan(5));
        return b;
    }

    public static byte[] Frame(byte type, uint id, uint value)
    {
        Span<byte> t = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(t, value);
        return Frame(type, id, t);
    }

    public static uint Id(ReadOnlySpan<byte> msg) => BinaryPrimitives.ReadUInt32BigEndian(msg[1..]);
    public static uint U32(ReadOnlySpan<byte> msg, int at) => BinaryPrimitives.ReadUInt32BigEndian(msg[at..]);
}

/// <summary>Адрес назначения в формате SOCKS5: [atyp u8][адрес][порт u16].</summary>
internal readonly record struct Dest(string Host, IPAddress? Ip, ushort Port)
{
    public override string ToString() => Ip is { AddressFamily: AddressFamily.InterNetworkV6 } ? $"[{Ip}]:{Port}" : $"{Host}:{Port}";

    public static Dest FromIp(IPAddress ip, int port)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return new Dest(ip.ToString(), ip, (ushort)port);
    }

    public int Size => 1 + (Ip == null ? 1 + Encoding.ASCII.GetByteCount(Host) : Ip.AddressFamily == AddressFamily.InterNetwork ? 4 : 16) + 2;

    public int Write(Span<byte> dst)
    {
        int p = 0;
        if (Ip == null)
        {
            dst[p++] = 3;
            var n = Encoding.ASCII.GetBytes(Host, dst[(p + 1)..]);
            dst[p++] = (byte)n;
            p += n;
        }
        else
        {
            dst[p++] = Ip.AddressFamily == AddressFamily.InterNetwork ? (byte)1 : (byte)4;
            Ip.TryWriteBytes(dst[p..], out var n);
            p += n;
        }
        BinaryPrimitives.WriteUInt16BigEndian(dst[p..], Port);
        return p + 2;
    }

    public byte[] ToBytes()
    {
        var b = new byte[Size];
        Write(b);
        return b;
    }

    /// <summary>Разобрать адрес; возвращает число прочитанных байт или -1.</summary>
    public static int TryRead(ReadOnlySpan<byte> src, out Dest dest)
    {
        dest = default;
        if (src.Length < 1) return -1;
        int p = 1;
        switch (src[0])
        {
            case 1:
                if (src.Length < p + 4 + 2) return -1;
                var v4 = new IPAddress(src.Slice(p, 4));
                p += 4;
                dest = new Dest(v4.ToString(), v4, BinaryPrimitives.ReadUInt16BigEndian(src[p..]));
                return p + 2;
            case 4:
                if (src.Length < p + 16 + 2) return -1;
                var v6 = new IPAddress(src.Slice(p, 16));
                p += 16;
                if (v6.IsIPv4MappedToIPv6) v6 = v6.MapToIPv4();
                dest = new Dest(v6.ToString(), v6, BinaryPrimitives.ReadUInt16BigEndian(src[p..]));
                return p + 2;
            case 3:
                if (src.Length < 2) return -1;
                int len = src[1];
                p = 2;
                if (len == 0 || src.Length < p + len + 2) return -1;
                var host = Encoding.ASCII.GetString(src.Slice(p, len));
                p += len;
                var port = BinaryPrimitives.ReadUInt16BigEndian(src[p..]);
                // «Домен», который на самом деле IP-адрес
                dest = IPAddress.TryParse(host, out var ip) ? FromIp(ip, port) : new Dest(host, null, port);
                return p + 2;
            default:
                return -1;
        }
    }
}

/// <summary>Куда туннель отправляет сообщения (одно Steam-соединение или петля в самопроверке).</summary>
internal interface ILink
{
    /// <summary>Надёжная упорядоченная доставка (данные TCP, служебные сообщения).</summary>
    void SendReliable(byte[] msg);
    /// <summary>Ненадёжная доставка (UDP); при перегрузке сообщение может потеряться.</summary>
    void SendUnreliable(byte[] msg);
}

/// <summary>Счётчики трафика для интерфейса.</summary>
internal sealed class Traffic
{
    private long _up, _down;
    public long Up => Interlocked.Read(ref _up);
    public long Down => Interlocked.Read(ref _down);
    public void AddUp(long n) => Interlocked.Add(ref _up, n);
    public void AddDown(long n) => Interlocked.Add(ref _down, n);
}
