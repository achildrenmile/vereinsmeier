<#import "field.ftl" as field>
<#-- Copy of keycloak.v2 (26.8.2) with one change: the checkbox is on by default. After a password reset, somebody who is
     signed in with the old password must not stay signed in. -->
<#macro logoutOtherSessions>
    <div id="kc-form-options" class="${properties.kcFormOptionsClass!}">
        <div class="${properties.kcFormOptionsWrapperClass!}">
            <@field.checkbox name="logout-sessions" label=msg("logoutOtherSessions") value=true />
        </div>
    </div>
</#macro>
