<#-- Branded layout for all HTML mails; values from theme.properties (environment variables). -->
<#macro emailLayout>
<html lang="${(locale.language)!"de"}">
<body style="margin:0;padding:0;background:#f4f4f0;font-family:Arial,Helvetica,sans-serif;color:#2b2b2b;">
<table role="presentation" width="100%" cellpadding="0" cellspacing="0" style="background:#f4f4f0;padding:24px 0;">
<tr><td align="center">
  <table role="presentation" width="600" cellpadding="0" cellspacing="0" style="max-width:600px;width:100%;background:#ffffff;border-radius:8px;overflow:hidden;">
    <tr><td style="background:${properties.clubBrand};border-bottom:4px solid ${properties.clubAccent};padding:16px 24px;color:#ffffff;font-size:18px;font-weight:bold;">
      <#-- Logo left, name in the middle, emblem right; both images are decorative, the name is text. -->
      <table role="presentation" width="100%" cellpadding="0" cellspacing="0" border="0"><tr>
        <#if properties.clubLogoUrl?has_content><td width="1" valign="middle" style="vertical-align:middle;padding-right:12px;width:1%;white-space:nowrap;"><img src="${properties.clubLogoUrl}" alt="" height="48" style="display:block;height:48px;width:auto;border:0;"></td></#if>
        <td width="100%" align="${properties.clubEmblemUrl?has_content?then('center','left')}" valign="middle" style="width:100%;vertical-align:middle;color:#ffffff;font-size:18px;font-weight:bold;text-align:${properties.clubEmblemUrl?has_content?then('center','left')};">${properties.clubName?has_content?then(properties.clubName, realmName!"")}</td>
        <#if properties.clubEmblemUrl?has_content><td width="1" align="right" valign="middle" style="vertical-align:middle;padding-left:12px;width:1%;white-space:nowrap;text-align:right;"><img src="${properties.clubEmblemUrl}" alt="" height="48" style="display:block;height:48px;width:auto;border:0;"></td></#if>
      </tr></table>
    </td></tr>
    <tr><td style="padding:24px;font-size:15px;line-height:1.5;">
      <#nested>
    </td></tr>
    <#if properties.clubImprintUrl?has_content || properties.clubPrivacyUrl?has_content>
    <tr><td style="padding:12px 24px;border-top:1px solid #e5e5e0;font-size:12px;color:#777777;">
      <#if properties.clubImprintUrl?has_content><a href="${properties.clubImprintUrl}" style="color:#777777;">Impressum</a></#if>
      <#if properties.clubImprintUrl?has_content && properties.clubPrivacyUrl?has_content> &middot; </#if>
      <#if properties.clubPrivacyUrl?has_content><a href="${properties.clubPrivacyUrl}" style="color:#777777;">Datenschutz</a></#if>
    </td></tr>
    </#if>
  </table>
</td></tr>
</table>
</body>
</html>
</#macro>
