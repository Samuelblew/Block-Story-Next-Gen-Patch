using System;
using System.Collections.Generic;
using UnityEngine;

// Opcoes do mod dentro do menu ESC do jogo (pagina de graficos, abaixo do DLSS), com
// os proprios controles do jogo (NGUI): lista de escolhas (UIRadios) e slider
// (UISlider), clonados dos que ja estao na pagina. Cada linha le e grava um valor
// do mod; o menu e conferido a cada quadro (o clique nem sempre chega por evento) e
// acompanha mudancas feitas por fora (atalhos, F11).
internal sealed class ModMenu
{
    private abstract class Row
    {
        public string Title;
        public UILabel Label;
        public abstract float Height(float gap);
        public abstract GameObject Create(Transform content, Transform holder, UIRadios radioTemplate, UISlider sliderTemplate);
        public abstract void Poll();
        public abstract void Refresh();
    }

    private sealed class ChoiceRow : Row
    {
        public string[] Options;      // valores (internos)
        public string[] Names;        // textos mostrados (idioma do jogo)
        public Func<string> Get;
        public Action<string> Set;
        public UIRadios Radios;
        private string shown;

        public override float Height(float gap) => Mathf.Max(1, Mathf.CeilToInt(Options.Length / (float)Columns)) * Padding + gap * 0.6f;
        private int Columns => Mathf.Min(Options.Length, 3);
        private int Padding => Radios != null ? Radios.padding : 30;

        public override GameObject Create(Transform content, Transform holder, UIRadios radioTemplate, UISlider sliderTemplate)
        {
            if (radioTemplate == null)
                return null;
            var go = UnityEngine.Object.Instantiate(radioTemplate.gameObject, holder);
            foreach (var preference in go.GetComponents<RadiosPreference>())
                UnityEngine.Object.DestroyImmediate(preference);
            Radios = go.GetComponent<UIRadios>();
            Radios.options = new List<UIRadios.Option>();
            for (int i = 0; i < Options.Length; i++)
                Radios.options.Add(new UIRadios.Option { name = Names != null && i < Names.Length ? Names[i] : Options[i], value = Options[i], translate = false });
            Radios.colums = Columns;
            // Dentro do quadro: 2 colunas largas, 3 mais juntas.
            Radios.cpacing = Options.Length > 2 ? 185 : 260;
            Radios.functionName = string.Empty;
            Radios.eventReceiver = null;
            Radios.value = Get();
            shown = Radios.value;
            go.name = "BS " + Title;
            return go;
        }

        public override void Poll()
        {
            if (Radios == null || !Radios.gameObject.activeInHierarchy)
                return;
            foreach (var option in Radios.options)
            {
                if (option?.checkbox == null || !option.checkbox.isChecked)
                    continue;
                if (option.value != shown)
                {
                    shown = option.value;
                    if (option.value != Get())
                        Set(option.value);
                }
                break;
            }
        }

        public override void Refresh()
        {
            if (Radios == null)
                return;
            string now = Get();
            if (now != shown)
            {
                shown = now;
                Radios.selection = now;
            }
        }
    }

    // Atalho: [tecla atual] [Mudar] [Nenhuma]. "Mudar" espera a proxima tecla (Esc cancela).
    private sealed class KeyRow : Row
    {
        public Func<string> Get;
        public Action<string> Set;
        public UIRadios Radios;
        private bool listening;
        private float listenSince;

        public override float Height(float gap) => (Radios != null ? Radios.padding : 30) + gap * 0.6f;

        public override GameObject Create(Transform content, Transform holder, UIRadios radioTemplate, UISlider sliderTemplate)
        {
            if (radioTemplate == null)
                return null;
            var go = UnityEngine.Object.Instantiate(radioTemplate.gameObject, holder);
            foreach (var preference in go.GetComponents<RadiosPreference>())
                UnityEngine.Object.DestroyImmediate(preference);
            Radios = go.GetComponent<UIRadios>();
            Radios.options = new List<UIRadios.Option>
            {
                new UIRadios.Option { name = KeyName(Get()), value = "key", translate = false },
                new UIRadios.Option { name = ModText.T("rebind"), value = "rebind", translate = false },
                new UIRadios.Option { name = ModText.T("none"), value = "none", translate = false }
            };
            Radios.colums = 3;
            Radios.cpacing = 185;
            Radios.functionName = string.Empty;
            Radios.eventReceiver = null;
            Radios.value = "key";
            go.name = "BS " + Title;
            return go;
        }

        private static string KeyName(string key) => string.IsNullOrEmpty(key) || key == "None" ? "-" : key;

        private string Checked()
        {
            foreach (var option in Radios.options)
                if (option?.checkbox != null && option.checkbox.isChecked)
                    return option.value;
            return "key";
        }

        private void ShowKey(string text)
        {
            var box = Radios.options[0].checkbox;
            var label = box != null ? box.transform.parent.GetComponentInChildren<UILabel>(true) : null;
            if (label != null)
                label.text = text;
        }

        public override void Poll()
        {
            if (Radios == null || !Radios.gameObject.activeInHierarchy || Radios.options.Count < 3)
                return;
            var keyboard = UnityEngine.InputSystem.Keyboard.current;
            if (listening)
            {
                if (keyboard == null || Time.unscaledTime - listenSince < 0.15f)
                    return;
                foreach (var control in keyboard.allKeys)
                {
                    if (control == null || !control.wasPressedThisFrame)
                        continue;
                    if (control.keyCode != UnityEngine.InputSystem.Key.Escape)
                        Set(control.keyCode.ToString());
                    listening = false;
                    Radios.selection = "key";
                    ShowKey(KeyName(Get()));
                    return;
                }
                return;
            }
            string chosen = Checked();
            if (chosen == "rebind")
            {
                listening = true;
                listenSince = Time.unscaledTime;
                ShowKey(ModText.T("press"));
            }
            else if (chosen == "none")
            {
                Set("None");
                Radios.selection = "key";
                ShowKey(KeyName(Get()));
            }
        }

        public override void Refresh()
        {
            if (Radios != null && !listening && Radios.options.Count > 0)
                ShowKey(KeyName(Get()));
        }
    }

    private sealed class SliderRow : Row
    {
        public float Min, Max, Step;
        public string Format;
        public Func<float> Get;
        public Action<float> Set;
        public UISlider Slider;
        private float shown = float.NaN;

        public override float Height(float gap) => gap * 1.4f;

        public override GameObject Create(Transform content, Transform holder, UIRadios radioTemplate, UISlider sliderTemplate)
        {
            if (sliderTemplate == null)
                return null;
            var go = UnityEngine.Object.Instantiate(sliderTemplate.gameObject, holder);
            // Sem a preferencia do jogo (gravaria no PlayerPrefs com a chave dele).
            foreach (var preference in go.GetComponents<FloatPreference>())
                UnityEngine.Object.DestroyImmediate(preference);
            Slider = go.GetComponent<UISlider>();
            Slider.numberOfSteps = 0;
            Slider.functionName = string.Empty;
            Slider.eventReceiver = null;
            Label = go.GetComponentInChildren<UILabel>(true);
            if (Label != null)
                Label.translate = false;
            go.name = "BS " + Title;
            Refresh();
            return go;
        }

        private float Value01(float v) => Mathf.Clamp01((v - Min) / Mathf.Max(Max - Min, 1e-4f));
        private float FromSlider(float t)
        {
            float v = Mathf.Lerp(Min, Max, Mathf.Clamp01(t));
            return Step > 0f ? Mathf.Round(v / Step) * Step : v;
        }

        public override void Poll()
        {
            if (Slider == null || !Slider.gameObject.activeInHierarchy)
                return;
            float v = FromSlider(Slider.sliderValue);
            if (!Mathf.Approximately(v, shown))
            {
                shown = v;
                if (!Mathf.Approximately(v, Get()))
                    Set(v);
                UpdateLabel(v);
            }
        }

        public override void Refresh()
        {
            if (Slider == null)
                return;
            float now = Get();
            if (!Mathf.Approximately(now, shown))
            {
                shown = now;
                Slider.sliderValue = Value01(now);
                UpdateLabel(now);
            }
        }

        private void UpdateLabel(float v)
        {
            if (Label != null)
                Label.text = Title + ": " + v.ToString(Format);
        }
    }

    private readonly List<Row> rows = new List<Row>();
    private readonly List<GameObject> created = new List<GameObject>();
    private readonly System.Action<string> log;
    private readonly Action<ModMenu> define;
    private Transform installedIn;
    private float nextScan;
    private string language;

    // define: registra as linhas (com os textos no idioma atual). E chamado de novo
    // quando o idioma do jogo muda, e o menu e remontado.
    public ModMenu(Action<ModMenu> define, System.Action<string> log)
    {
        this.define = define;
        this.log = log;
        language = ModText.CurrentName();
        define(this);
    }

    public void Toggle(string title, Func<bool> get, Action<bool> set) =>
        rows.Add(new ChoiceRow
        {
            Title = title, Options = new[] { "on", "off" }, Names = new[] { ModText.T("on"), ModText.T("off") },
            Get = () => get() ? "on" : "off", Set = v => set(v == "on")
        });

    public void Key(string title, Func<string> get, Action<string> set) =>
        rows.Add(new KeyRow { Title = title, Get = get, Set = set });

    // options: valores internos; names: textos mostrados.
    public void Choice(string title, string[] options, string[] names, Func<string> get, Action<string> set) =>
        rows.Add(new ChoiceRow { Title = title, Options = options, Names = names, Get = get, Set = set });

    public void Slider(string title, float min, float max, float step, string format, Func<float> get, Action<float> set) =>
        rows.Add(new SliderRow { Title = title, Min = min, Max = max, Step = step, Format = format, Get = get, Set = set });

    // Chamado a cada quadro.
    public void Update()
    {
        string now = ModText.CurrentName();
        if (now != language)
        {
            language = now;
            foreach (var go in created)
                if (go != null)
                    UnityEngine.Object.DestroyImmediate(go);
            created.Clear();
            rows.Clear();
            define(this);
            installedIn = null;
            nextScan = 0f;
        }
        if (installedIn == null && Time.unscaledTime >= nextScan)
        {
            nextScan = Time.unscaledTime + 1f;
            TryInstall();
        }
        if (installedIn == null)
            return;
        foreach (var row in rows)
        {
            row.Poll();
            row.Refresh();
        }
    }

    // Pagina de graficos dentro do jogo: onde o DLSS ja entrou (lista "DLSS").
    private void TryInstall()
    {
        Transform content = null;
        foreach (var radios in Resources.FindObjectsOfTypeAll<UIRadios>())
        {
            if (radios != null && radios.gameObject.name == "DLSS" && radios.gameObject.scene.IsValid() && radios.transform.parent != null)
            {
                content = radios.transform.parent;
                break;
            }
        }
        // Sem DLSS (indisponivel): a pagina dos sliders de qualidade do jogo.
        if (content == null && Time.unscaledTime > 15f)
            foreach (var t in Resources.FindObjectsOfTypeAll<Transform>())
                if (t != null && t.parent != null && t.gameObject.scene.IsValid() &&
                    (t.name == "Slider - Terrain Quality" || t.name == "Slider Terrain Quality"))
                {
                    content = t.parent;
                    break;
                }
        if (content == null)
            return;
        for (int i = 0; i < content.childCount; i++)
            if (content.GetChild(i).name == "BS titulo do mod")
            {
                installedIn = content;
                return;
            }
        UIRadios radioTemplate = null;
        foreach (var radios in Resources.FindObjectsOfTypeAll<UIRadios>())
            if (radios != null && radios.prefab != null && radios.gameObject.scene.IsValid() && radios.gameObject.name != "DLSS"
                && !radios.gameObject.name.StartsWith("BS ", StringComparison.Ordinal))
            {
                radioTemplate = radios;
                if (radios.gameObject.name.IndexOf("Resolution", StringComparison.OrdinalIgnoreCase) >= 0)
                    break;
            }
        UISlider sliderTemplate = null;
        foreach (Transform child in content)
        {
            var slider = child.GetComponent<UISlider>();
            if (slider != null && child.name.StartsWith("Slider", StringComparison.Ordinal))
            {
                sliderTemplate = slider;
                break;
            }
        }
        UILabel titleTemplate = null;
        foreach (var label in content.GetComponentsInChildren<UILabel>(true))
            if (label.text != null && label.text.IndexOf("Qual", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                titleTemplate = label;
                break;
            }
        if (radioTemplate == null || sliderTemplate == null)
            return;

        float gap = 48f;
        float lowest = float.MaxValue;
        float x = sliderTemplate.transform.localPosition.x;
        foreach (Transform child in content)
            lowest = Mathf.Min(lowest, child.localPosition.y);
        // O DLSS ocupa varias linhas: comeca bem abaixo do item mais baixo.
        float y = lowest - gap * 2.5f;
        var holder = new GameObject("BS menu holder");
        holder.SetActive(false);

        UILabel header = NewLabel(titleTemplate, holder.transform, content, "BS titulo do mod", ModText.T("header"), x, y);
        if (header != null)
            created.Add(header.gameObject);
        y -= gap;
        foreach (var row in rows)
        {
            bool isSlider = row is SliderRow;
            if (!isSlider)
            {
                var title = NewLabel(titleTemplate, holder.transform, content, "BS titulo " + row.Title, row.Title, x, y);
                if (title != null)
                    created.Add(title.gameObject);
                y -= gap * 0.8f;
            }
            var go = row.Create(content, holder.transform, radioTemplate, sliderTemplate);
            if (go == null)
                continue;
            go.transform.SetParent(content, false);
            go.transform.localPosition = new Vector3(x, y, 0f);
            go.SetActive(true);
            created.Add(go);
            y -= row.Height(gap);
        }
        UnityEngine.Object.Destroy(holder);
        var scroll = content.GetComponentInParent<UIDraggablePanel>();
        if (scroll != null)
            scroll.UpdateScrollbars(true);
        installedIn = content;
        log?.Invoke("Menu do mod entrou nos graficos do jogo (" + rows.Count + " opcoes).");
    }

    private static UILabel NewLabel(UILabel template, Transform holder, Transform content, string name, string text, float x, float y)
    {
        if (template == null)
            return null;
        var go = UnityEngine.Object.Instantiate(template.gameObject, holder);
        go.name = name;
        var label = go.GetComponent<UILabel>();
        label.translate = false;
        label.text = text;
        go.transform.SetParent(content, false);
        go.transform.localPosition = new Vector3(x, y, 0f);
        go.SetActive(true);
        return label;
    }
}
