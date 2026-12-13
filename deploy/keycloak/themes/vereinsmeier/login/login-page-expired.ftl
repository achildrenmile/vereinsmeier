<#import "template.ftl" as layout>
<#import "buttons.ftl" as buttons>
<#-- Keycloak shows this page when a form is sent twice, also when the browser repeats a slow request by itself. For
     "forgot password" the first request is usually still running and the mail arrives. The text says nothing about
     whether the account exists, and asks first: the page also comes after "forgot password" was opened but not sent. -->
<#assign reset = url.loginAction?contains("/login-actions/reset-credentials")>
<@layout.registrationLayout displayMessage=false; section>
    <#if section = "header">
        ${msg("pageExpiredTitle")}
    <#elseif section = "form">
        <div id="kc-page-expired">
            <p id="instruction1" class="instruction"><#if reset>${msg("vmResetRepeated")}<#else>${msg("vmPageExpired")}</#if></p>
            <@buttons.actionGroup>
                <#if !reset><@buttons.buttonLink id="loginContinueLink" href=url.loginAction label="vmContinue" class=["kcButtonPrimaryClass", "kcButtonBlockClass"]/></#if>
                <@buttons.buttonLink id="loginRestartLink" href=url.loginRestartFlowUrl label="vmToLogin"/>
            </@buttons.actionGroup>
        </div>
    </#if>
</@layout.registrationLayout>
