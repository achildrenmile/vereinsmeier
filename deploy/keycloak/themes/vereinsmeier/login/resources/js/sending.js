// One submit of "forgot password" and "new password": Keycloak answers only after the mail server took the mail, and a
// second submit in the meantime gets the page "no longer valid". Without JavaScript the forms work as before.
(function () {
  var FORMS = { "kc-reset-password-form": true, "kc-passwd-update-form": true };
  var LABEL = document.documentElement.lang === "en" ? "Sending …" : "Wird gesendet …";
  var active = null;
  function reset() {
    if (!active) return;
    clearTimeout(active.timer);
    active.button.disabled = false;
    active.button.textContent = active.label;
    active = null;
  }
  document.addEventListener("submit", function (event) {
    if (!FORMS[event.target.id] || event.defaultPrevented) return;
    if (active) { event.preventDefault(); return; }
    var button = event.target.querySelector("button[type=submit], input[type=submit]");
    if (!button) return;
    active = { button: button, label: button.textContent, timer: setTimeout(reset, 60000) };
    // After the browser has collected the form data.
    setTimeout(function () { if (active) { button.disabled = true; button.textContent = LABEL; } }, 0);
  });
  // Back button: the browser may show the old page again as it was left.
  window.addEventListener("pageshow", function (event) { if (event.persisted) reset(); });
})();
