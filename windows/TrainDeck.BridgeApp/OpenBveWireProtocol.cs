using System;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;

namespace TrainDeck.OpenBve;

internal static class OpenBveWireProtocol
{
    public const int Version = 1;
    public const int MaxMessageChars = 4096;
    public const string PipeName = "TrainDeck.OpenBVE.v1";

    public static string Serialize(OpenBveWireMessage message)
    {
        if (message is null)
        {
            throw new ArgumentNullException(nameof(message));
        }
        message.Version = Version;
        var serializer = new DataContractJsonSerializer(typeof(OpenBveWireMessage));
        using var stream = new MemoryStream();
        serializer.WriteObject(stream, message);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static bool TryDeserialize(string? value, out OpenBveWireMessage message)
    {
        message = new OpenBveWireMessage();
        if (value == null || string.IsNullOrWhiteSpace(value) || value.Length > MaxMessageChars)
        {
            return false;
        }

        try
        {
            var serializer = new DataContractJsonSerializer(typeof(OpenBveWireMessage));
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(value));
            if (serializer.ReadObject(stream) is not OpenBveWireMessage parsed || parsed.Version != Version)
            {
                return false;
            }

            message = parsed;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }
}

[DataContract]
internal sealed class OpenBveWireMessage
{
    [DataMember(Name = "version", Order = 0)] public int Version { get; set; } = OpenBveWireProtocol.Version;
    [DataMember(Name = "type", Order = 1)] public string Type { get; set; } = "";
    [DataMember(Name = "sequence", Order = 2, EmitDefaultValue = false)] public long Sequence { get; set; }
    [DataMember(Name = "control", Order = 3, EmitDefaultValue = false)] public string Control { get; set; } = "";
    [DataMember(Name = "state", Order = 4, EmitDefaultValue = false)] public string State { get; set; } = "";
    [DataMember(Name = "value", Order = 5, EmitDefaultValue = false)] public double? Value { get; set; }
    [DataMember(Name = "deckKey", Order = 6, EmitDefaultValue = false)] public string DeckKey { get; set; } = "";
    [DataMember(Name = "profileName", Order = 7, EmitDefaultValue = false)] public string ProfileName { get; set; } = "";
    [DataMember(Name = "speedKmh", Order = 8, EmitDefaultValue = false)] public double? SpeedKmh { get; set; }
    [DataMember(Name = "positionM", Order = 9, EmitDefaultValue = false)] public double? PositionM { get; set; }
    [DataMember(Name = "powerNotch", Order = 10, EmitDefaultValue = false)] public int? PowerNotch { get; set; }
    [DataMember(Name = "brakeNotch", Order = 11, EmitDefaultValue = false)] public int? BrakeNotch { get; set; }
    [DataMember(Name = "reverser", Order = 12, EmitDefaultValue = false)] public int? Reverser { get; set; }
    [DataMember(Name = "maxPowerNotch", Order = 13, EmitDefaultValue = false)] public int? MaxPowerNotch { get; set; }
    [DataMember(Name = "maxBrakeNotch", Order = 14, EmitDefaultValue = false)] public int? MaxBrakeNotch { get; set; }
    [DataMember(Name = "doors", Order = 15, EmitDefaultValue = false)] public int? Doors { get; set; }
    [DataMember(Name = "signalAspect", Order = 16, EmitDefaultValue = false)] public int? SignalAspect { get; set; }
    [DataMember(Name = "signalDistanceM", Order = 17, EmitDefaultValue = false)] public double? SignalDistanceM { get; set; }
    [DataMember(Name = "message", Order = 18, EmitDefaultValue = false)] public string Message { get; set; } = "";
}
