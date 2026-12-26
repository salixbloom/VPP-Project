// Night or day colors, chosen in Settings and remembered by this browser (decision 0092). Loaded in
// the page's head, before anything is drawn, so a day user never sees a flash of night.
(() => {
  const KEY = "vpp-theme";
  const CHOICES = ["night", "day", "auto"];
  const light = window.matchMedia("(prefers-color-scheme: light)");
  let choice = "night";

  function read() {
    // Private windows can refuse storage. The choice then lasts until the page closes.
    try { return localStorage.getItem(KEY); } catch { return null; }
  }

  function apply(value) {
    choice = CHOICES.includes(value) ? value : "night";
    const theme = choice === "auto" ? (light.matches ? "day" : "night") : choice;
    if (document.documentElement.dataset.theme === theme) return;
    document.documentElement.dataset.theme = theme;
    window.dispatchEvent(new Event("themechange"));
  }

  window.siteTheme = {
    choice: () => choice,
    choose(value) {
      try { localStorage.setItem(KEY, value); } catch { /* see read */ }
      apply(value);
    },
  };
  apply(read());
  light.addEventListener("change", () => apply(choice));
  // Another tab of the same browser changed it.
  window.addEventListener("storage", event => { if (event.key === KEY) apply(event.newValue); });
})();
