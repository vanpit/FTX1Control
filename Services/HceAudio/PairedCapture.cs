// Opt-in via FTX1_HCE_PAIR and FTX1_HCE_DEVICE. Passive taps; no CAT requests or writes.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Avalonia.Threading;
using FTX1Control.ViewModels;

namespace FTX1Control.ViewModels
{
    public partial class MainViewModel
    {
        private int? ConfirmedHceRx(int vfo)
        {
            var s = _radioTuningState.Snapshot;
            var hz = vfo == 0 ? s.ConfirmedMainFrequencyHz : s.ConfirmedSubFrequencyHz;
            var mode = vfo == 0 ? s.ConfirmedMainModeCode : s.ConfirmedSubModeCode;
            var clar = _clarStates[vfo,0];
            var offset = _clarStates[vfo,1];
            var rx = Services.ReceiverReference.ReceiveHz(vfo, s.ConfirmedMainFrequencyHz,
                s.ConfirmedSubFrequencyHz, clar, offset);
            if (!IsConnected || IsTransmitting || s.ConfirmedIsTransmitting != false
                || hz == null || hz != (vfo == 0 ? MainFrequencyHz : SubFrequencyHz)
                || mode is not ('1' or '2') || mode != (vfo == 0 ? MainModeCode : SubModeCode)
                || rx == null)
                return null;
            for (int kind=0;kind<2;kind++)
                if (_clarRequested[vfo,kind] != null || _clarPending[vfo,kind] != null) return null;
            return rx;
        }

        internal Services.AudioReceiver? LiveHceReceiver(int vfo)
        {
            if (ConfirmedHceRx(vfo) is not int rx) return null;
            var s = _radioTuningState.Snapshot;
            var mode = vfo == 0 ? s.ConfirmedMainModeCode : s.ConfirmedSubModeCode;
            var filters = GetReceiverFilterOsdState(vfo, mode);
            if (Services.SpectrumFilterMapping.GetRfPassbandOffsets(filters, mode) is not { } band)
                return null;
            bool usb = mode == '2';
            var low = Math.Max(band.LeftHz, usb ? 300 : -2900);
            var high = Math.Min(band.RightHz, usb ? 2900 : -300);
            if (high - low < 1000) return null;
            return new(rx, usb ? Services.SsbMode.Usb : Services.SsbMode.Lsb, rx + low, rx + high,
                s.TransmitRevision, s.RoutingRevision, (vfo == 0 ? MainFrequencyHz : SubFrequencyHz) ?? 0,
                HashCode.Combine(filters, _agcModes[vfo], _clarStates[vfo,0], _clarStates[vfo,1],
                    TransmitVfo == vfo ? NoiseBlankerLevel : null, TransmitVfo == vfo ? DigitalNoiseReductionLevel : null));
        }

        internal object? CaptureHceReceiver(int vfo)
        {
            if (ConfirmedHceRx(vfo) is not int rx) return null;
            var s = _radioTuningState.Snapshot;
            var hz = vfo == 0 ? s.ConfirmedMainFrequencyHz : s.ConfirmedSubFrequencyHz;
            var mode = vfo == 0 ? s.ConfirmedMainModeCode : s.ConfirmedSubModeCode;
            return new { vfo, active=s.ConfirmedReceiveVfo, hz, mode, clar=_clarStates[vfo,0], offset=_clarStates[vfo,1],
                rx, s.TransmitRevision, s.RoutingRevision,
                filters=GetReceiverFilterOsdState(vfo,mode), agc=_agcModes[vfo],
                nb=TransmitVfo==vfo ? NoiseBlankerLevel : null,
                dnr=TransmitVfo==vfo ? DigitalNoiseReductionLevel : null };
        }
    }
}

namespace FTX1Control.Services
{
    internal sealed partial class EncoderOsdService
    {
        private readonly PairedCapture? _pairedCapture;
    }

    internal sealed class PairedCapture : IDisposable
    {
        private readonly DispatcherTimer _timer = new() { Interval=TimeSpan.FromMilliseconds(50) };
        private readonly Channel<Block> _queue = Channel.CreateBounded<Block>(128);
        private readonly record struct Block(int Kind,long Time,int Rate,long Center,long Session,byte[] Bytes);
        private readonly AudioSpectrumService _audio;
        private readonly SdrConnectSpectrumSource _source;
        private readonly Task _writer;
        private volatile bool _ready;
        private int _drops;
        internal bool Active { get; private set; } = true;

        internal static PairedCapture? TryStart(MainViewModel model, AudioSpectrumService audio,
            SdrConnectSpectrumSource source, Action refresh)
        {
            var folder = Environment.GetEnvironmentVariable("FTX1_HCE_PAIR");
            var device = Environment.GetEnvironmentVariable("FTX1_HCE_DEVICE");
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)
                || string.IsNullOrWhiteSpace(device) || device != model.AudioInputDeviceId) return null;
            return new PairedCapture(folder,device,model,audio,source,refresh);
        }

        private PairedCapture(string folder,string device,MainViewModel model,AudioSpectrumService audio,
            SdrConnectSpectrumSource source,Action refresh)
        {
            Directory.CreateDirectory(folder);
            var file = Path.Combine(folder,DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff")+".pair");
            var started = Stopwatch.GetTimestamp();
            _audio=audio;
            _source=source;
            var channel = model.AudioChannel;
            _writer = Task.Run(async () =>
            {
                using var output = new BinaryWriter(new FileStream(file,FileMode.CreateNew,FileAccess.Write,FileShare.Read));
                output.Write(Stopwatch.Frequency);
                await foreach (var b in _queue.Reader.ReadAllAsync())
                {
                    output.Write(b.Kind); output.Write(b.Time); output.Write(b.Rate);
                    output.Write(b.Center); output.Write(b.Session);
                    output.Write(b.Bytes.Length); output.Write(b.Bytes);
                }
                output.Write(-1); output.Write(_drops);
            });
            audio.ResearchPcm += Pcm;
            source.IqSamplesReceived += Iq;
            _timer.Tick += (_,_) =>
            {
                var now = Stopwatch.GetTimestamp();
                if (Stopwatch.GetElapsedTime(started,now).TotalSeconds >= 120 || _writer.IsCompleted
                    || model.AudioInputDeviceId!=device || model.AudioChannel!=channel)
                {
                    Dispose();
                    refresh();
                    return;
                }
                var state = model.CaptureHceReceiver(channel);
                _ready=state!=null;
                Push(new(0,now,0,channel,0,JsonSerializer.SerializeToUtf8Bytes(state)));
            };
            _timer.Start();
        }

        private void Push(Block b)
        {
            if (!_queue.Writer.TryWrite(b)) Interlocked.Increment(ref _drops);
        }

        private void Pcm(List<float> samples,int rate,int selected,int channels,long session,long now)
        {
            if (_ready && samples.Count>0 && channels==2)
                Push(new(1,now,rate,selected,session,MemoryMarshal.AsBytes(CollectionsMarshal.AsSpan(samples)).ToArray()));
        }

        private void Iq(byte[] payload,int offset,int count,long center,uint rate)
        {
            if (_ready) Push(new(2,Stopwatch.GetTimestamp(),(int)rate,center,0,payload.AsSpan(offset,count).ToArray()));
        }

        public void Dispose()
        {
            if (!Active) return;
            Active=false;
            _ready=false;
            _timer.Stop();
            _audio.ResearchPcm-=Pcm;
            _source.IqSamplesReceived-=Iq;
            _queue.Writer.TryComplete();
            try { _writer.GetAwaiter().GetResult(); }
            catch (Exception ex) { Trace.TraceError("HCE pair: "+ex.Message); }
        }
    }
}
