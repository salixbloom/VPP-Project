using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;

namespace Sim.Benchmarks;

/// <summary>
/// Candidate unit-of-measure wrapper for the evaluation in decision record 0002.
/// A single-field readonly struct over <see cref="float"/>, matching the state-precision rule in
/// record 0007.
/// </summary>
public readonly record struct PowerKw(float Value)
{
    public static PowerKw operator +(PowerKw a, PowerKw b) => new(a.Value + b.Value);

    public static PowerKw operator -(PowerKw a, PowerKw b) => new(a.Value - b.Value);

    public static PowerKw operator *(PowerKw a, float scale) => new(a.Value * scale);

    // CA2225 requires named alternates for every operator on a public type. This is part of the
    // cost being measured: each unit type carries operators plus this boilerplate.
    public static PowerKw Add(PowerKw left, PowerKw right) => left + right;

    public static PowerKw Subtract(PowerKw left, PowerKw right) => left - right;

    public static PowerKw Multiply(PowerKw left, float right) => left * right;
}

/// <summary>
/// Decides record 0002's open question by measurement rather than assumption: does wrapping state
/// in a unit type cost anything in a struct-of-arrays step kernel?
///
/// Three things are under test: scalar throughput, whether the arrays can still be reinterpreted
/// for SIMD, and allocation (which must be zero per PLAN.md 1.2 and 1.15).
/// </summary>
[MemoryDiagnoser]
[ShortRunJob]
// Two jobs on purpose: ShortRun (out-of-process, properly isolated) plus InProcess. They disagreed
// about the scalar wrapper penalty - 0.983x vs 1.135x - which is how we learned that penalty is
// within noise rather than real. Keeping both makes that cross-check routine. See record 0002.
[InProcess]
public class UnitStructBenchmarks
{
    // 100,000 homes - the Spokane target in PLAN.md, not the 1,000,000 stretch goal, so the arrays
    // stay in a realistic cache-pressure range for a single step.
    private const int HomeCount = 100_000;

    private float[] _baseKw = [];
    private float[] _hvacKw = [];
    private float[] _pvKw = [];
    private float[] _netKw = [];

    private UnitsNet.Power[] _baseUnitsNet = [];
    private UnitsNet.Power[] _hvacUnitsNet = [];
    private UnitsNet.Power[] _pvUnitsNet = [];
    private UnitsNet.Power[] _netUnitsNet = [];

    private PowerKw[] _baseTyped = [];
    private PowerKw[] _hvacTyped = [];
    private PowerKw[] _pvTyped = [];
    private PowerKw[] _netTyped = [];

    [GlobalSetup]
    public void Setup()
    {
        // Sizes are reported, not benchmarked: timing `Unsafe.SizeOf<T>()` measures a
        // constant-folded call and says nothing about the type. Record 0007 puts state in float
        // (4 bytes), so anything larger multiplies the state arrays at 1,000,000 homes.
        Console.WriteLine($"// sizeof(float)         = {Unsafe.SizeOf<float>()} bytes");
        Console.WriteLine($"// sizeof(PowerKw)       = {Unsafe.SizeOf<PowerKw>()} bytes");
        Console.WriteLine($"// sizeof(UnitsNet.Power) = {Unsafe.SizeOf<UnitsNet.Power>()} bytes");

        _baseKw = new float[HomeCount];
        _hvacKw = new float[HomeCount];
        _pvKw = new float[HomeCount];
        _netKw = new float[HomeCount];
        _baseTyped = new PowerKw[HomeCount];
        _hvacTyped = new PowerKw[HomeCount];
        _pvTyped = new PowerKw[HomeCount];
        _netTyped = new PowerKw[HomeCount];
        _baseUnitsNet = new UnitsNet.Power[HomeCount];
        _hvacUnitsNet = new UnitsNet.Power[HomeCount];
        _pvUnitsNet = new UnitsNet.Power[HomeCount];
        _netUnitsNet = new UnitsNet.Power[HomeCount];

        for (int i = 0; i < HomeCount; i++)
        {
            float b = 0.3f + (i % 17) * 0.1f;
            float h = (i % 5) * 0.8f;
            float pv = (i % 3) * 1.2f;
            _baseKw[i] = b;
            _hvacKw[i] = h;
            _pvKw[i] = pv;
            _baseTyped[i] = new PowerKw(b);
            _hvacTyped[i] = new PowerKw(h);
            _pvTyped[i] = new PowerKw(pv);
            _baseUnitsNet[i] = UnitsNet.Power.FromKilowatts(b);
            _hvacUnitsNet[i] = UnitsNet.Power.FromKilowatts(h);
            _pvUnitsNet[i] = UnitsNet.Power.FromKilowatts(pv);
        }
    }

    /// <summary>The same kernel through UnitsNet's Power quantity.</summary>
    [Benchmark]
    public void Scalar_UnitsNet()
    {
        UnitsNet.Power[] b = _baseUnitsNet, h = _hvacUnitsNet, pv = _pvUnitsNet, net = _netUnitsNet;
        for (int i = 0; i < b.Length; i++)
        {
            net[i] = b[i] + h[i] - pv[i];
        }
    }

    /// <summary>Baseline step kernel on raw floats: net = base + hvac - pv (sign per record 0001).</summary>
    [Benchmark(Baseline = true)]
    public void Scalar_Float()
    {
        float[] b = _baseKw, h = _hvacKw, pv = _pvKw, net = _netKw;
        for (int i = 0; i < b.Length; i++)
        {
            net[i] = b[i] + h[i] - pv[i];
        }
    }

    /// <summary>The same kernel through the unit type and its operators.</summary>
    [Benchmark]
    public void Scalar_TypedStruct()
    {
        PowerKw[] b = _baseTyped, h = _hvacTyped, pv = _pvTyped, net = _netTyped;
        for (int i = 0; i < b.Length; i++)
        {
            net[i] = b[i] + h[i] - pv[i];
        }
    }

    /// <summary>Vectorised baseline over raw floats.</summary>
    [Benchmark]
    public void Simd_Float()
    {
        Span<float> b = _baseKw, h = _hvacKw, pv = _pvKw, net = _netKw;
        Step(b, h, pv, net);
    }

    /// <summary>
    /// Vectorised through the unit type. The question this answers: can a
    /// <c>Span&lt;PowerKw&gt;</c> be reinterpreted as <c>Span&lt;float&gt;</c> so the same SIMD
    /// kernel applies? If this works, unit types do not block vectorisation.
    /// </summary>
    [Benchmark]
    public void Simd_TypedStruct_ViaCast()
    {
        Span<float> b = MemoryMarshal.Cast<PowerKw, float>(_baseTyped);
        Span<float> h = MemoryMarshal.Cast<PowerKw, float>(_hvacTyped);
        Span<float> pv = MemoryMarshal.Cast<PowerKw, float>(_pvTyped);
        Span<float> net = MemoryMarshal.Cast<PowerKw, float>(_netTyped);
        Step(b, h, pv, net);
    }

    private static void Step(
        ReadOnlySpan<float> b, ReadOnlySpan<float> h, ReadOnlySpan<float> pv, Span<float> net)
    {
        int width = System.Numerics.Vector<float>.Count;
        int i = 0;
        for (; i <= b.Length - width; i += width)
        {
            var vb = new System.Numerics.Vector<float>(b.Slice(i, width));
            var vh = new System.Numerics.Vector<float>(h.Slice(i, width));
            var vpv = new System.Numerics.Vector<float>(pv.Slice(i, width));
            (vb + vh - vpv).CopyTo(net.Slice(i, width));
        }

        for (; i < b.Length; i++)
        {
            net[i] = b[i] + h[i] - pv[i];
        }
    }
}
