// Optional comfort only; every page works without JavaScript.
"use strict";

// Fills in the usual port when the protocol or encryption changes, unless the user typed a port of their own.
const standardPorts = {
    Imap: { Tls: 993, StartTls: 143, None: 143 },
    Pop3: { Tls: 995, StartTls: 110, None: 110 },
    Smtp: { Tls: 465, StartTls: 587, None: 25 },
};
const known = Object.values(standardPorts).flatMap(p => Object.values(p)).map(String);

function follow(portId, securityId, protocol) {
    const port = document.getElementById(portId);
    const security = document.getElementById(securityId);
    const update = () => {
        if (port.value === "" || known.includes(port.value)) {
            port.value = standardPorts[protocol()][security.value];
        }
    };
    security.addEventListener("change", update);
    return update;
}

const protocolBox = document.getElementById("Input_Protocol");
if (protocolBox) {
    const updateIncoming = follow("Input_IncomingPort", "Input_IncomingSecurity", () => protocolBox.value);
    follow("Input_SmtpPort", "Input_SmtpSecurity", () => "Smtp");
    protocolBox.addEventListener("change", updateIncoming);
}

// A new calendar account starts with the time zone of this computer.
const zoneBox = document.querySelector("select[data-detect]");
if (zoneBox && zoneBox.value === "UTC") {
    const zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
    if ([...zoneBox.options].some(o => o.value === zone)) {
        zoneBox.value = zone;
    }
}

for (const form of document.querySelectorAll("form[data-confirm]")) {
    form.addEventListener("submit", event => {
        if (!window.confirm(form.dataset.confirm)) {
            event.preventDefault();
        }
    });
}
