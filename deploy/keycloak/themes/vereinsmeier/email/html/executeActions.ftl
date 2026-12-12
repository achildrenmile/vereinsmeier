<#import "template.ftl" as layout>
<@layout.emailLayout>
${kcSanitize(msg("executeActionsBodyHtml", link, linkExpiration, realmName, linkExpirationFormatter(linkExpiration)))?no_esc}
<#if properties.clubAppUrl?has_content><p>${msg("clubAppHint")} <a href="${properties.clubAppUrl}">${properties.clubAppUrl}</a></p></#if>
</@layout.emailLayout>
