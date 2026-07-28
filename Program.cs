//#define RANGEDBG

using System;
using System.Data.SqlTypes;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Security.Principal;
using SDL3;

class Program
{
	static short[] s_rawSample;
	static int s_playhead;

	static Program()
	{
		using (var sampleStream = File.OpenRead("sample.raw"))
		{
			int frames = (int)sampleStream.Length / 4;

			s_rawSample = new short[frames * 2];

			var sampleBytes = MemoryMarshal.Cast<short, byte>(s_rawSample.AsSpan());

			sampleStream.ReadExactly(sampleBytes);
		}
	}

	static void Main()
	{
		SDL.Init(SDL.InitFlags.Audio);

		var audioSpec =
			new SDL.AudioSpec()
			{
				Channels = 2,
				Format = SDL.AudioFormat.AudioS16LE,
				Freq = 44100,
			};

		SDL.AudioStreamCallback audioCallback = AudioCallback;

		var audioStream = SDL.OpenAudioDeviceStream(
			SDL.AudioDeviceDefaultPlayback,
			audioSpec,
			audioCallback,
			default);

		if (audioStream == default)
		{
			Console.WriteLine("Audio stream initialization failed");
			return;
		}

		double bassDBGain = 0;
		double trebleDBGain = 0;

		s_newBassParams.CalculateLowShelf(bassDBGain);
		s_haveNewBassParams = true;

		s_newTrebleParams.CalculateHighShelf(trebleDBGain);
		s_haveNewTrebleParams = true;

		SDL.ResumeAudioStreamDevice(audioStream);

		void LogLevels()
		{
			Console.WriteLine("Bass: {0:+#0;-#0; 00} dB   Treble: {1:+#0;-#0; 00} dB", bassDBGain, trebleDBGain);

			Console.Write("Gain: {0:###0.##}%    Clip: ", s_gain * 100.0);

			if (s_clipOrder == 1)
				Console.WriteLine("linear");
			else
				Console.WriteLine("order {0}", s_clipOrder);
		}

		LogLevels();

		bool keepRunning = true;

		while (keepRunning)
		{
			var keyInfo = Console.ReadKey(intercept: true);

			char ch = char.ToLower(keyInfo.KeyChar);

			switch (ch)
			{
				case 'e':
				case 'o':
				{
					switch (ch)
					{
						case 'e': bassDBGain = Math.Min(15, bassDBGain + 3); break;
						case 'o': bassDBGain = Math.Max(-12, bassDBGain - 3); break;
					}

					s_haveNewBassParams = false;
					s_newBassParams.CalculateLowShelf(bassDBGain);
					s_haveNewBassParams = true;

					break;
				}
				case '.':
				case ',':
				{
					switch (ch)
					{
						case '.': trebleDBGain = Math.Min(12, trebleDBGain + 3); break;
						case ',': trebleDBGain = Math.Max(-12, trebleDBGain - 3); break;
					}

					s_haveNewTrebleParams = false;
					s_newTrebleParams.CalculateHighShelf(trebleDBGain);
					s_haveNewTrebleParams = true;

					break;
				}

				case 'q': s_gain /= 1.1; break;
				case 'j': s_gain *= 1.1; break;

				case '1': s_clipOrder = 1; break;
				case '3': s_clipOrder = 3; break;
				case '5': s_clipOrder = 5; break;
				case '7': s_clipOrder = 7; break;

				case (char)27:
				{
					keepRunning = false;
					break;
				}
			}

			LogLevels();
		}

		SDL.PauseAudioStreamDevice(audioStream);

		// Keep reference alive.
		audioCallback.ToString();
	}

	static short[] s_audioBuffer = new short[8192];

	static short s_leftOverRight;
	static bool s_haveLeftOverRight;

	static double s_gain = 1;
	static int s_clipOrder = 1;

	static void AudioCallback(nint userData, IntPtr stream, int additionalAmount, int totalAmount)
	{
		Span<short> buffer = s_audioBuffer;
		int samplesGenerated = 0;

		if (s_haveLeftOverRight)
		{
			buffer[0] = s_leftOverRight;
			buffer = buffer.Slice(1);
			samplesGenerated++;

			s_haveLeftOverRight = false;
		}

		if (buffer.Length > additionalAmount)
			buffer = buffer.Slice(0, additionalAmount);

		while (buffer.Length >= 2)
		{
			GenerateSample(out buffer[0], out buffer[1]);
			buffer = buffer.Slice(2);
			samplesGenerated += 2;
		}

		if (buffer.Length == 1)
		{
			GenerateSample(out buffer[0], out s_leftOverRight);
			s_haveLeftOverRight = true;
			samplesGenerated++;
		}

		SDL.PutAudioStreamData(stream, MemoryMarshal.Cast<short, byte>(s_audioBuffer), samplesGenerated * 2);
	}

	struct IIRParams
	{
		public double B0, B1, B2;
		public double A1, A2;

		public override string ToString() => $"{B0} {B1} {B2} {A1} {A2}";

		struct Calculator
		{
			const double Fₛ = 44100;
			const double f0 = 1000; // centre frequency between bass and treble shelves

			const double S = 2; // Slope parameter -- slightly steeper than critically-damped

			const double ω0 = 2 * Math.PI * (f0 / Fₛ);

			double A;

			double cos_ω0;
			double sin_ω0;

			double α, β;

			public Calculator(double dbGain)
			{
				A = Math.Pow(10.0, dbGain / 40.0);

				cos_ω0 = Math.Cos(ω0);
				sin_ω0 = Math.Sin(ω0);

				α = 0.5 * sin_ω0 * Math.Sqrt((A + 1/A) * (1/S - 1) + 2);
				β = 2 * α * Math.Sqrt(A);
			}

			public void GetLowShelfParameters(out IIRParams param)
			{
				double a0 = (A + 1) + (A - 1) * cos_ω0 + β;

				param.B0 = A * ((A + 1) - (A - 1) * cos_ω0 + β) / a0;
				param.B1 = 2 * A * ((A - 1) - (A + 1) * cos_ω0) / a0;
				param.B2 = A * ((A + 1) - (A - 1) * cos_ω0 - β) / a0;

				param.A1 = -2 * ((A - 1) + (A + 1) * cos_ω0) / a0;
				param.A2 = ((A + 1) + (A - 1) * cos_ω0 - β) / a0;
			}

			public void GetHighShelfParameters(out IIRParams param)
			{
				double a0 = (A + 1) - (A - 1) * cos_ω0 + β;

				param.B0 = A * ((A + 1) + (A - 1) * cos_ω0 + β) / a0;
				param.B1 = -2 * A * ((A - 1) + (A + 1) * cos_ω0) / a0;
				param.B2 = A * ((A + 1) + (A - 1) * cos_ω0 - β) / a0;

				param.A1 = 2 * ((A - 1) - (A + 1) * cos_ω0) / a0;
				param.A2 = ((A + 1) - (A - 1) * cos_ω0 - β) / a0;
			}
		}

		public void CalculateLowShelf(double dbGain)
		{
			// Bass filter; passes high frequencies unchanged, attenuates low frequencies
			new Calculator(dbGain).GetLowShelfParameters(out this);
		}

		public void CalculateHighShelf(double dbGain)
		{
			// Treble filter; passes low frequencies unchanged, attenuates high frequencies
			new Calculator(dbGain).GetHighShelfParameters(out this);
		}
	}

	struct IIRState
	{
		public double W1;
		public double W2;
	}

	struct IIRFilter
	{
		public IIRParams Params;
		public IIRState StateLeft;
		public IIRState StateRight;

		public void ProcessSample(ref double left, ref double right)
		{
			double outputLeft = Params.B0 * left + StateLeft.W1;

#if RANGEDBG
			if (!double.IsFinite(outputLeft))
				System.Diagnostics.Debugger.Break();
#endif

			double newW1 = Params.B1 * left - Params.A1 * outputLeft + StateLeft.W2;
			double newW2 = Params.B2 * left - Params.A2 * outputLeft;

#if RANGEDBG
			if (!double.IsFinite(newW1) || !double.IsFinite(newW2)
			 || (Math.Abs(newW1) > 1e20) || (Math.Abs(newW2) > 1e20))
				System.Diagnostics.Debugger.Break();
#endif

			StateLeft.W1 = newW1;
			StateLeft.W2 = newW2;

			double outputRight = Params.B0 * right + StateRight.W1;

#if RANGEDBG
			if (!double.IsFinite(outputRight))
				System.Diagnostics.Debugger.Break();
#endif

			newW1 = Params.B1 * right - Params.A1 * outputRight + StateRight.W2;
			newW2 = Params.B2 * right - Params.A2 * outputRight;

#if RANGEDBG
			if (!double.IsFinite(newW1) || !double.IsFinite(newW2)
			 || (Math.Abs(newW1) > 1e20) || (Math.Abs(newW2) > 1e20))
				System.Diagnostics.Debugger.Break();
#endif

			StateRight.W1 = newW1;
			StateRight.W2 = newW2;

			left = outputLeft;
			right = outputRight;
		}
	}

	static IIRFilter s_bassFilter;
	static IIRFilter s_trebleFilter;

	static IIRParams s_newBassParams;
	static IIRParams s_newTrebleParams;

	static bool s_haveNewBassParams;
	static bool s_haveNewTrebleParams;

	static void GenerateSample(out short clampedLeft, out short clampedRight)
	{
		if (s_haveNewBassParams)
		{
			s_bassFilter.Params = s_newBassParams;
			s_haveNewBassParams = false;
		}

		if (s_haveNewTrebleParams)
		{
			s_trebleFilter.Params = s_newTrebleParams;
			s_haveNewTrebleParams = false;
		}

		double left = s_rawSample[s_playhead++];
		double right = s_rawSample[s_playhead++];

		if (s_playhead >= s_rawSample.Length)
			s_playhead = 0;

		s_bassFilter.ProcessSample(ref left, ref right);
		s_trebleFilter.ProcessSample(ref left, ref right);

		left *= s_gain;
		right *= s_gain;

		clampedLeft = ClampOverdrive(left);
		clampedRight = ClampOverdrive(right);
	}

	static short ClampOverdrive(double value)
	{
		if (s_clipOrder > 1)
		{
			value = value * (1.0 / 32767.0);

			if (value > 1.0)
				value = 1.0;
			else if (value < -1.0)
				value = -1.0;
			else
			{
				double accum = value;

				for (int i = 2; i < s_clipOrder; i++)
					accum *= value;

				value = (value - accum / s_clipOrder) * s_clipOrder / (s_clipOrder - 1);
			}

			value *= 32767.5 - 0.5;
		}

		return (short)Math.Clamp(value, short.MinValue, short.MaxValue);
	}
}
