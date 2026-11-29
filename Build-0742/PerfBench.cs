using System.Collections.Generic;
using System.Text;
using UnityEngine;

// Medicao de desempenho dentro do jogo (F12). Desliga o VSync e o limite de FPS
// durante o teste, mede o tempo de quadro com tudo ligado e depois com cada recurso
// desligado (um por vez), e grava uma tabela no log. O jogador deve ficar parado
// olhando para uma cena tipica. Tudo volta ao estado original no fim.
internal sealed class PerfBench
{
    public sealed class Feature
    {
        public string Name;
        public System.Action<bool> Set;     // true = ligado
        public System.Func<bool> Get;
    }

    private const float Settle = 1.2f;
    private const float Measure = 3f;

    private readonly System.Action<string> log;
    private readonly List<Feature> features = new List<Feature>();
    private readonly Dictionary<Feature, bool> original = new Dictionary<Feature, bool>();
    private readonly List<float> samples = new List<float>();
    private readonly List<double> gpu = new List<double>();
    private readonly List<double> cpuMain = new List<double>();
    private readonly List<double> cpuRender = new List<double>();
    private readonly StringBuilder report = new StringBuilder();
    private readonly FrameTiming[] timings = new FrameTiming[1];
    private int step = -1;          // -1 parado; 0 tudo ligado; 1..n um desligado; n+1 tudo desligado
    private float stepStart;
    private int savedVSync;
    private int savedTarget;
    private float baseline;

    public bool Running => step >= 0;
    public System.Func<string> Context { get; set; }
    public System.Action<bool> Saving { get; set; }   // false durante o teste: nada vai para o .cfg

    public PerfBench(System.Action<string> log) => this.log = log;

    public void Add(string name, System.Func<bool> get, System.Action<bool> set) =>
        features.Add(new Feature { Name = name, Get = get, Set = set });

    public void Start()
    {
        if (Running)
            return;
        original.Clear();
        foreach (var f in features)
            original[f] = f.Get();
        Saving?.Invoke(false);
        savedVSync = QualitySettings.vSyncCount;
        savedTarget = Application.targetFrameRate;
        report.Clear();
        report.AppendLine("Desempenho (F12) - VSync " + savedVSync + ", limite " + savedTarget + " FPS, tela "
            + Screen.width + "x" + Screen.height + (Context != null ? ", " + Context() : ""));
        QualitySettings.vSyncCount = 0;
        Application.targetFrameRate = -1;
        Begin(0);
        log?.Invoke("Desempenho: medindo, fique parado (" + (features.Count + 2) * (Settle + Measure) + " s).");
    }

    private void Begin(int next)
    {
        step = next;
        stepStart = Time.unscaledTime;
        samples.Clear();
        gpu.Clear();
        cpuMain.Clear();
        cpuRender.Clear();
        for (int i = 0; i < features.Count; i++)
        {
            Feature f = features[i];
            bool on = original[f];
            if (step == features.Count + 1)
                on = false;
            else if (step >= 1 && step - 1 == i)
                on = false;
            if (f.Get() != on)
                f.Set(on);
        }
    }

    public void Update()
    {
        if (!Running)
            return;
        float elapsed = Time.unscaledTime - stepStart;
        FrameTimingManager.CaptureFrameTimings();
        if (elapsed > Settle)
        {
            samples.Add(Time.unscaledDeltaTime * 1000f);
            if (FrameTimingManager.GetLatestTimings(1, timings) > 0)
            {
                gpu.Add(timings[0].gpuFrameTime);
                cpuMain.Add(timings[0].cpuMainThreadFrameTime);
                cpuRender.Add(timings[0].cpuRenderThreadFrameTime);
            }
        }
        if (elapsed < Settle + Measure)
            return;

        string label = step == 0 ? "Tudo ligado"
            : step == features.Count + 1 ? "Tudo do mod desligado"
            : "Sem " + features[step - 1].Name;
        float avg = Average(samples);
        float p95 = Percentile(samples, 0.95f);
        if (step == 0)
            baseline = avg;
        string delta = step == 0 ? "" : "  (ganho " + (baseline - avg).ToString("0.0") + " ms)";
        report.Append("  ").Append(label.PadRight(28)).Append(avg.ToString("0.0").PadLeft(6)).Append(" ms  ")
            .Append((1000f / Mathf.Max(avg, 0.01f)).ToString("0").PadLeft(4)).Append(" FPS  p95 ")
            .Append(p95.ToString("0.0")).Append(" ms");
        if (gpu.Count > 0 && Average(gpu) > 0.01)
            report.Append("  GPU ").Append(Average(gpu).ToString("0.0")).Append("  CPU ")
                .Append(Average(cpuMain).ToString("0.0")).Append("/").Append(Average(cpuRender).ToString("0.0"));
        report.AppendLine(delta);

        if (step >= features.Count + 1)
            Finish();
        else
            Begin(step + 1);
    }

    private void Finish()
    {
        foreach (var f in features)
            if (f.Get() != original[f])
                f.Set(original[f]);
        QualitySettings.vSyncCount = savedVSync;
        Application.targetFrameRate = savedTarget;
        step = -1;
        Saving?.Invoke(true);
        foreach (string line in report.ToString().Split('\n'))
            if (line.Trim().Length > 0)
                log?.Invoke(line.TrimEnd());
    }

    private static float Average(List<float> list)
    {
        if (list.Count == 0)
            return 0f;
        float sum = 0f;
        foreach (float v in list)
            sum += v;
        return sum / list.Count;
    }

    private static double Average(List<double> list)
    {
        if (list.Count == 0)
            return 0;
        double sum = 0;
        foreach (double v in list)
            sum += v;
        return sum / list.Count;
    }

    private static float Percentile(List<float> list, float p)
    {
        if (list.Count == 0)
            return 0f;
        var copy = new List<float>(list);
        copy.Sort();
        return copy[Mathf.Clamp(Mathf.RoundToInt(p * (copy.Count - 1)), 0, copy.Count - 1)];
    }
}
