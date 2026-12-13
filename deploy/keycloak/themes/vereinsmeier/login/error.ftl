<#import "template.ftl" as layout>
<#-- Copy of base (26.8.2) with one change: without a "Home URL" of the client the page links to the app (VM_THEME_APP_URL). -->
<#assign appUrl = (client.baseUrl)!"">
<#if !appUrl?has_content><#assign appUrl = properties.clubAppUrl!""></#if>
<@layout.registrationLayout displayMessage=false; section>
    <#if section = "header">
        ${kcSanitize(msg("errorTitle"))?no_esc}
    <#elseif section = "form">
        <div id="kc-error-message">
            <p class="instruction">${kcSanitize(message.summary)?no_esc}</p>
            <#if traceId??>
                <p class="instruction" id="traceId">${msg("traceIdSupportMessage", traceId)}</p>
            </#if>
            <#if skipLink??>
            <#elseif appUrl?has_content>
                <p><a id="backToApplication" href="${appUrl}">${msg("vmToLogin")}</a></p>
            </#if>
        </div>
    </#if>
</@layout.registrationLayout>
