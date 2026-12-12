// The club branding is a light design. keycloak.v2 switches PatternFly to dark mode when the
// browser prefers it, which leaves a dark card on the light club background. Keep it light.
(function () {
  var root = document.documentElement;
  var DARK = "pf-v5-theme-dark";
  function light() { if (root.classList.contains(DARK)) root.classList.remove(DARK); }
  light();
  new MutationObserver(light).observe(root, { attributes: true, attributeFilter: ["class"] });
})();
