// Adds imprint and privacy links (from club/club.js) below the login card.
(function () {
  function add() {
    var club = window.vereinsmeierClub || {};
    var links = [["Impressum", club.imprintUrl], ["Datenschutz", club.privacyUrl]].filter(function (l) {
      return typeof l[1] === "string" && /^https:\/\//.test(l[1]);
    });
    var container = document.querySelector(".pf-v5-c-login__container");
    if (!links.length || !container || document.getElementById("vm-legal")) return;
    var footer = document.createElement("footer");
    footer.id = "vm-legal";
    links.forEach(function (l) {
      var a = document.createElement("a");
      a.href = l[1]; a.textContent = l[0]; a.target = "_blank"; a.rel = "noopener";
      footer.appendChild(a);
    });
    container.appendChild(footer);
  }
  if (document.readyState === "loading") document.addEventListener("DOMContentLoaded", add); else add();
})();
