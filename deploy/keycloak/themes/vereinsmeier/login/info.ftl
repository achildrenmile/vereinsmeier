<#import "template.ftl" as layout>
<#-- Copy of base (26.8.2) with one change: without a "Home URL" of the client the page links to the app (VM_THEME_APP_URL),
     so that it is no dead end after a password was set. -->
<#assign appUrl = (client.baseUrl)!"">
<#if !appUrl?has_content><#assign appUrl = properties.clubAppUrl!""></#if>
<@layout.registrationLayout displayMessage=false; section>
    <#if section = "header">
        <#if messageHeader??>
            ${kcSanitize(msg("${messageHeader}"))?no_esc}
        <#else>
            ${message.summary}
        </#if>
    <#elseif section = "form">
    <div id="kc-info-message">
        <p class="instruction">${message.summary}<#if requiredActions??><#list requiredActions>: <b><#items as reqActionItem>${kcSanitize(msg("requiredAction.${reqActionItem}"))?no_esc}<#sep>, </#items></b></#list><#else></#if></p>
        <#if skipLink??>
        <#else>
            <#if pageRedirectUri?has_content>
                <p><a href="${pageRedirectUri}">${msg("backToApplication")}</a></p>
            <#elseif actionUri?has_content>
                <p><a href="${actionUri}">${msg("proceedWithAction")}</a></p>
            <#elseif appUrl?has_content>
                <p><a id="vm-to-login" href="${appUrl}">${msg("vmToLogin")}</a></p>
            </#if>
        </#if>
    </div>
    </#if>
</@layout.registrationLayout>
