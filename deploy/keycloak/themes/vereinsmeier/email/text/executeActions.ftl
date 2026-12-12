<#ftl output_format="plainText">
${msg("executeActionsBody", link, linkExpiration, realmName, linkExpirationFormatter(linkExpiration))}
<#if properties.clubAppUrl?has_content>

${msg("clubAppHint")} ${properties.clubAppUrl}
</#if>
