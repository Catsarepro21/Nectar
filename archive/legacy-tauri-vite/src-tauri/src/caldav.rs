use std::time::Duration;

use chrono::{Duration as Days, Local, NaiveDate, NaiveDateTime, TimeZone, Utc};
use reqwest::Url;
use tauri::AppHandle;

use crate::calendar_sync::{
    self, CalEvent, CalInfo, SourceData, ACCOUNT_KEY, LOOKAHEAD_DAYS, LOOKBACK_DAYS,
};

const KEYRING_SERVICE: &str = "Nectar CalDAV";
pub const AUTH_ERROR: &str = "Login failed. Check the username and app password.";
const CALDAV_NS: &str = "urn:ietf:params:xml:ns:caldav";

pub struct Creds {
    pub url: String,
    pub username: String,
    pub password: String,
}

fn keyring_account(url: &str, username: &str) -> Result<String, String> {
    let origin = normalize_base(url)?.origin().ascii_serialization();
    Ok(format!("{origin}|{username}"))
}

fn entry(url: &str, username: &str) -> Result<keyring::Entry, String> {
    keyring::Entry::new(KEYRING_SERVICE, &keyring_account(url, username)?).map_err(|e| e.to_string())
}

fn legacy_entry(username: &str) -> Result<keyring::Entry, String> {
    keyring::Entry::new(KEYRING_SERVICE, username).map_err(|e| e.to_string())
}

fn load_password(url: &str, username: &str) -> Option<String> {
    entry(url, username).ok()?.get_password().ok()
}

fn configured(app: &AppHandle) -> Option<(String, String)> {
    let enabled = crate::utils::get_setting_str(app, "nectar-caldav-enabled").as_deref() == Some("true");
    let url = crate::utils::get_setting_str(app, "nectar-caldav-url").filter(|s| !s.is_empty())?;
    let username = crate::utils::get_setting_str(app, "nectar-caldav-username").filter(|s| !s.is_empty())?;
    enabled.then_some((url, username))
}

pub fn stored_credentials(app: &AppHandle) -> Option<Creds> {
    let (url, username) = configured(app)?;
    let password = load_password(&url, &username)?;
    Some(Creds { url, username, password })
}

pub fn is_connected(app: &AppHandle) -> bool {
    configured(app).is_some_and(|(url, user)| load_password(&url, &user).is_some())
}

pub fn error_chain(e: &dyn std::error::Error) -> String {
    let mut parts = vec![e.to_string()];
    let mut source = e.source();
    while let Some(s) = source {
        parts.push(s.to_string());
        source = s.source();
    }
    parts.join(": ")
}

fn is_loopback_host(url: &Url) -> bool {
    url.host_str().is_some_and(|host| {
        host.eq_ignore_ascii_case("localhost")
            || host.trim_matches(['[', ']']).parse::<std::net::IpAddr>().is_ok_and(|ip| ip.is_loopback())
    })
}

fn normalize_base(raw: &str) -> Result<Url, String> {
    let mut s = raw.trim().to_string();
    if !s.contains("://") {
        s = format!("https://{}", s);
    }
    let mut url = Url::parse(&s).map_err(|_| "That server address isn't valid.".to_string())?;
    if !url.origin().is_tuple() || !url.username().is_empty() || url.password().is_some() {
        return Err("That server address isn't valid.".to_string());
    }
    if url.scheme() != "https" && !(url.scheme() == "http" && is_loopback_host(&url)) {
        return Err("Use HTTPS for CalDAV servers outside localhost.".to_string());
    }
    if url.path().is_empty() || url.path() == "/" {
        url.set_path("/remote.php/dav/");
    }
    Ok(url)
}

fn is_same_origin(base: &Url, target: &Url) -> bool {
    matches!(base.scheme(), "http" | "https")
        && matches!(target.scheme(), "http" | "https")
        && !(base.scheme() == "https" && target.scheme() != "https")
        && base.origin().is_tuple()
        && target.origin() == base.origin()
}

fn resolve_same_origin(base: &Url, href: &str) -> Result<Url, String> {
    let resolved = base.join(href.trim()).map_err(|e| e.to_string())?;
    if !is_same_origin(base, &resolved) {
        return Err(format!(
            "Refused CalDAV URL on a different origin than {}: {}",
            base.origin().ascii_serialization(),
            resolved.origin().ascii_serialization()
        ));
    }
    Ok(resolved)
}

async fn dav(
    client: &reqwest::Client,
    method: &str,
    url: &Url,
    base: &Url,
    creds: &Creds,
    depth: &str,
    body: String,
) -> Result<String, String> {
    if !is_same_origin(base, url) {
        return Err(format!(
            "Refused CalDAV request to a different origin than {}: {}",
            base.origin().ascii_serialization(),
            url.origin().ascii_serialization()
        ));
    }
    let method = reqwest::Method::from_bytes(method.as_bytes()).map_err(|e| e.to_string())?;
    let resp = client
        .request(method, url.clone())
        .basic_auth(&creds.username, Some(&creds.password))
        .header("Depth", depth)
        .header("Content-Type", "application/xml; charset=utf-8")
        .body(body)
        .send()
        .await
        .map_err(|e| {
            let detail = error_chain(&e);
            if e.is_timeout() {
                "The server took too long to respond.".to_string()
            } else if e.is_connect() {
                format!("Couldn't connect to {}: {}", url.host_str().unwrap_or("the server"), detail)
            } else {
                format!("Request failed: {}", detail)
            }
        })?;
    let status = resp.status();
    if status == reqwest::StatusCode::UNAUTHORIZED {
        return Err(AUTH_ERROR.to_string());
    }
    if !status.is_success() {
        return Err(format!("The server answered {} at {}.", status.as_u16(), url));
    }
    resp.text().await.map_err(|e| e.to_string())
}

fn href_inside(doc: &roxmltree::Document, parent: &str) -> Option<String> {
    doc.descendants()
        .find(|n| n.is_element() && n.tag_name().name() == parent)
        .and_then(|n| n.descendants().find(|c| c.is_element() && c.tag_name().name() == "href"))
        .and_then(|h| h.text())
        .map(|t| t.trim().to_string())
        .filter(|t| !t.is_empty())
}

const DISCOVERY_BODY: &str = r#"<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:prop><d:current-user-principal/><c:calendar-home-set/></d:prop></d:propfind>"#;

const LIST_BODY: &str = r#"<?xml version="1.0" encoding="utf-8"?><d:propfind xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav" xmlns:a="http://apple.com/ns/ical/"><d:prop><d:resourcetype/><d:displayname/><a:calendar-color/><c:supported-calendar-component-set/></d:prop></d:propfind>"#;

async fn discover_home(client: &reqwest::Client, creds: &Creds, base: &Url) -> Result<Url, String> {
    let xml = dav(client, "PROPFIND", base, base, creds, "0", DISCOVERY_BODY.to_string()).await?;
    let (home, principal) = {
        let doc = roxmltree::Document::parse(&xml).map_err(|_| "The server sent an unreadable response.".to_string())?;
        (href_inside(&doc, "calendar-home-set"), href_inside(&doc, "current-user-principal"))
    };
    if let Some(home) = home {
        return resolve_same_origin(base, &home);
    }
    if let Some(principal) = principal {
        let principal_url = resolve_same_origin(base, &principal)?;
        let xml = dav(client, "PROPFIND", &principal_url, base, creds, "0", DISCOVERY_BODY.to_string()).await?;
        let home = {
            let doc = roxmltree::Document::parse(&xml).map_err(|_| "The server sent an unreadable response.".to_string())?;
            href_inside(&doc, "calendar-home-set")
        };
        if let Some(home) = home {
            return resolve_same_origin(&principal_url, &home);
        }
    }
    Ok(base.clone())
}

struct RemoteCalendar {
    url: Url,
    name: String,
    color: Option<String>,
}

async fn list_calendars(client: &reqwest::Client, creds: &Creds, base: &Url, home: &Url) -> Result<Vec<RemoteCalendar>, String> {
    let xml = dav(client, "PROPFIND", home, base, creds, "1", LIST_BODY.to_string()).await?;
    parse_calendar_list(&xml, home)
}

fn parse_calendar_list(xml: &str, home: &Url) -> Result<Vec<RemoteCalendar>, String> {
    let doc = roxmltree::Document::parse(xml).map_err(|_| "The server sent an unreadable response.".to_string())?;
    let mut out = Vec::new();
    for resp in doc.descendants().filter(|n| n.is_element() && n.tag_name().name() == "response") {
        let is_calendar = resp.descendants().any(|n| {
            n.is_element()
                && n.tag_name().name() == "calendar"
                && n.tag_name().namespace() == Some(CALDAV_NS)
                && n.parent().map(|p| p.tag_name().name() == "resourcetype").unwrap_or(false)
        });
        if !is_calendar {
            continue;
        }
        let comps: Vec<&str> = resp
            .descendants()
            .filter(|n| n.is_element() && n.tag_name().name() == "comp")
            .filter_map(|n| n.attribute("name"))
            .collect();
        if !comps.is_empty() && !comps.iter().any(|c| c.eq_ignore_ascii_case("VEVENT")) {
            continue;
        }
        let Some(href) = resp
            .children()
            .find(|n| n.is_element() && n.tag_name().name() == "href")
            .and_then(|n| n.text())
        else {
            continue;
        };
        let Ok(url) = resolve_same_origin(home, href) else { continue };
        let text_of = |name: &str| {
            resp.descendants()
                .find(|n| n.is_element() && n.tag_name().name() == name)
                .and_then(|n| n.text())
                .map(|t| t.trim().to_string())
                .filter(|t| !t.is_empty())
        };
        let color = text_of("calendar-color").map(|c| if c.starts_with('#') && c.len() == 9 { c[..7].to_string() } else { c });
        let name = text_of("displayname").unwrap_or_else(|| "Calendar".to_string());
        out.push(RemoteCalendar { url, name, color });
    }
    Ok(out)
}

pub fn unfold(ics: &str) -> Vec<String> {
    let mut out: Vec<String> = Vec::new();
    for raw in ics.split('\n') {
        let line = raw.trim_end_matches('\r');
        if (line.starts_with(' ') || line.starts_with('\t')) && !out.is_empty() {
            if let Some(last) = out.last_mut() {
                last.push_str(&line[1..]);
            }
        } else {
            out.push(line.to_string());
        }
    }
    out
}

pub fn unescape(s: &str) -> String {
    let mut out = String::with_capacity(s.len());
    let mut chars = s.chars();
    while let Some(c) = chars.next() {
        if c == '\\' {
            match chars.next() {
                Some('n') | Some('N') => out.push('\n'),
                Some(other) => out.push(other),
                None => {}
            }
        } else {
            out.push(c);
        }
    }
    out
}

pub fn parse_when(params: &str, value: &str) -> Option<(i64, bool)> {
    let v = value.trim();
    let params = params.to_ascii_uppercase();
    if params.contains("VALUE=DATE") && !params.contains("DATE-TIME") || v.len() == 8 {
        let date = NaiveDate::parse_from_str(v, "%Y%m%d").ok()?;
        let local = Local.from_local_datetime(&date.and_hms_opt(0, 0, 0)?).earliest()?;
        return Some((local.timestamp_millis(), true));
    }
    if let Some(utc) = v.strip_suffix('Z') {
        let naive = NaiveDateTime::parse_from_str(utc, "%Y%m%dT%H%M%S").ok()?;
        return Some((Utc.from_utc_datetime(&naive).timestamp_millis(), false));
    }
    let naive = NaiveDateTime::parse_from_str(v, "%Y%m%dT%H%M%S").ok()?;
    Some((Local.from_local_datetime(&naive).earliest()?.timestamp_millis(), false))
}

#[derive(Default)]
struct RawEvent {
    uid: String,
    summary: String,
    location: Option<String>,
    status: String,
    start: Option<(String, String)>,
    end: Option<(String, String)>,
}

fn parse_ics(ics: &str, calendar: &str, color: &Option<String>) -> Vec<CalEvent> {
    let mut events = Vec::new();
    let mut current: Option<RawEvent> = None;
    let mut in_alarm = false;

    for line in unfold(ics) {
        let Some((head, value)) = line.split_once(':') else { continue };
        let mut parts = head.split(';');
        let name = parts.next().unwrap_or("").to_ascii_uppercase();
        let params = parts.collect::<Vec<_>>().join(";");

        match (name.as_str(), value.trim()) {
            ("BEGIN", "VEVENT") => current = Some(RawEvent::default()),
            ("BEGIN", "VALARM") => in_alarm = true,
            ("END", "VALARM") => in_alarm = false,
            ("END", "VEVENT") => {
                if let Some(raw) = current.take() {
                    if let Some(event) = finish_event(raw, calendar, color) {
                        events.push(event);
                    }
                }
            }
            _ if in_alarm => {}
            _ => {
                if let Some(raw) = current.as_mut() {
                    match name.as_str() {
                        "UID" => raw.uid = value.trim().to_string(),
                        "SUMMARY" => raw.summary = unescape(value),
                        "LOCATION" => raw.location = Some(unescape(value)).filter(|l| !l.trim().is_empty()),
                        "STATUS" => raw.status = value.trim().to_ascii_uppercase(),
                        "DTSTART" => raw.start = Some((params, value.to_string())),
                        "DTEND" => raw.end = Some((params, value.to_string())),
                        _ => {}
                    }
                }
            }
        }
    }
    events
}

fn finish_event(raw: RawEvent, calendar: &str, color: &Option<String>) -> Option<CalEvent> {
    if raw.status == "CANCELLED" {
        return None;
    }
    let (start_params, start_value) = raw.start?;
    let (start, all_day) = parse_when(&start_params, &start_value)?;
    let end = raw
        .end
        .and_then(|(p, v)| parse_when(&p, &v))
        .map(|(ms, _)| ms)
        .unwrap_or(if all_day { start + 86_400_000 } else { start });
    let title = raw.summary.trim().to_string();
    Some(CalEvent {
        uid: raw.uid,
        calendar: calendar.to_string(),
        color: color.clone(),
        title: if title.is_empty() { "(No title)".to_string() } else { title },
        location: raw.location,
        all_day,
        start,
        end: end.max(start + 1),
    })
}

async fn fetch_events(
    client: &reqwest::Client,
    creds: &Creds,
    base: &Url,
    cal: &RemoteCalendar,
    from: &str,
    to: &str,
) -> Result<Vec<CalEvent>, String> {
    let body = format!(
        r#"<?xml version="1.0" encoding="utf-8"?><c:calendar-query xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:prop><d:getetag/><c:calendar-data><c:expand start="{from}" end="{to}"/></c:calendar-data></d:prop><c:filter><c:comp-filter name="VCALENDAR"><c:comp-filter name="VEVENT"><c:time-range start="{from}" end="{to}"/></c:comp-filter></c:comp-filter></c:filter></c:calendar-query>"#
    );
    let xml = dav(client, "REPORT", &cal.url, base, creds, "1", body).await?;
    parse_report(&xml, &cal.name, &cal.color)
}

fn parse_report(xml: &str, calendar: &str, color: &Option<String>) -> Result<Vec<CalEvent>, String> {
    let doc = roxmltree::Document::parse(xml).map_err(|_| "The server sent an unreadable response.".to_string())?;
    let mut events = Vec::new();
    for node in doc.descendants().filter(|n| n.is_element() && n.tag_name().name() == "calendar-data") {
        if let Some(ics) = node.text() {
            events.extend(parse_ics(ics, calendar, color));
        }
    }
    Ok(events)
}

pub async fn fetch_all(creds: &Creds) -> Result<(Vec<CalInfo>, Vec<CalEvent>), String> {
    let base = normalize_base(&creds.url)?;
    let redirect_base = base.clone();
    let redirect_policy = reqwest::redirect::Policy::custom(move |attempt| {
        if attempt.previous().len() >= 10 {
            attempt.error("Too many redirects.")
        } else if !is_same_origin(&redirect_base, attempt.url()) {
            let target_origin = attempt.url().origin().ascii_serialization();
            attempt.error(format!(
                "Refused cross-origin redirect from {} to {}",
                redirect_base.origin().ascii_serialization(),
                target_origin
            ))
        } else {
            attempt.follow()
        }
    });
    let client = reqwest::Client::builder()
        .timeout(Duration::from_secs(30))
        .user_agent("Nectar")
        .redirect(redirect_policy)
        .build()
        .map_err(|e| e.to_string())?;
    let home = discover_home(&client, creds, &base).await?;
    let calendars = list_calendars(&client, creds, &base, &home).await?;
    if calendars.is_empty() {
        return Err("No calendars were found at this address.".to_string());
    }

    let now = Local::now();
    let fmt = |t: chrono::DateTime<Local>| t.with_timezone(&Utc).format("%Y%m%dT%H%M%SZ").to_string();
    let from = fmt(now - Days::days(LOOKBACK_DAYS));
    let to = fmt(now + Days::days(LOOKAHEAD_DAYS));

    let mut events = Vec::new();
    let mut succeeded = 0;
    let mut last_error = None;
    for cal in &calendars {
        match fetch_events(&client, creds, &base, cal, &from, &to).await {
            Ok(mut list) => {
                succeeded += 1;
                events.append(&mut list);
            }
            Err(e) if e == AUTH_ERROR => return Err(e),
            Err(e) => last_error = Some(e),
        }
    }
    if succeeded == 0 {
        return Err(last_error.unwrap_or_else(|| "Couldn't read any calendar.".to_string()));
    }
    events.sort_by_key(|e| e.start);
    let infos = calendars.into_iter().map(|c| CalInfo { name: c.name, color: c.color }).collect();
    Ok((infos, events))
}

#[tauri::command]
pub async fn caldav_connect(
    app: AppHandle,
    url: String,
    username: String,
    password: String,
) -> Result<calendar_sync::CalendarState, String> {
    let url = url.trim().to_string();
    let username = username.trim().to_string();
    if url.is_empty() || username.is_empty() || password.is_empty() {
        return Err("Enter the server address, username and app password.".to_string());
    }

    let (calendars, events) = fetch_all(&Creds {
        url: url.clone(),
        username: username.clone(),
        password: password.clone(),
    })
    .await?;

    let previous_url = crate::utils::get_setting_str(&app, "nectar-caldav-url");
    let previous_user = crate::utils::get_setting_str(&app, "nectar-caldav-username");
    let next_account = keyring_account(&url, &username)?;
    entry(&url, &username)?
        .set_password(&password)
        .map_err(|e| format!("Couldn't save the password to Windows Credential Manager: {}", e))?;
    let current_user = username.clone();

    for (key, value) in [
        ("nectar-caldav-url", url),
        ("nectar-caldav-username", username),
        ("nectar-caldav-enabled", "true".to_string()),
    ] {
        crate::commands::save_setting(app.clone(), key.to_string(), serde_json::Value::String(value))?;
    }

    if let Some(previous_user) = previous_user.as_deref() {
        if let Some(previous_url) = previous_url.as_deref() {
            if keyring_account(previous_url, previous_user).is_ok_and(|previous| previous != next_account) {
                if let Ok(old) = entry(previous_url, previous_user) {
                    let _ = old.delete_credential();
                }
            }
        }
        if previous_user != current_user {
            if let Ok(old) = legacy_entry(previous_user) {
                let _ = old.delete_credential();
            }
        }
    }
    if let Ok(old) = legacy_entry(&current_user) {
        let _ = old.delete_credential();
    }

    calendar_sync::put_source(
        &app,
        ACCOUNT_KEY,
        SourceData {
            synced_at: Some(calendar_sync::now_ms()),
            error: None,
            calendars,
            events,
        },
    );
    Ok(calendar_sync::emit_state(&app))
}

#[tauri::command]
pub fn caldav_disconnect(app: AppHandle) -> Result<calendar_sync::CalendarState, String> {
    if let Some(username) = crate::utils::get_setting_str(&app, "nectar-caldav-username") {
        if let Some(url) = crate::utils::get_setting_str(&app, "nectar-caldav-url") {
            if let Ok(e) = entry(&url, &username) {
                let _ = e.delete_credential();
            }
        }
        if let Ok(e) = legacy_entry(&username) {
            let _ = e.delete_credential();
        }
    }
    calendar_sync::drop_source(&app, ACCOUNT_KEY);
    crate::commands::save_setting(
        app.clone(),
        "nectar-caldav-enabled".to_string(),
        serde_json::Value::String("false".to_string()),
    )?;
    Ok(calendar_sync::emit_state(&app))
}

#[cfg(test)]
mod tests {
    use super::*;

    const ICS: &str = "BEGIN:VCALENDAR\r\nBEGIN:VEVENT\r\nUID:a1\r\nSUMMARY:Team sync\\, weekly\r\nLOCATION:Room\r\n 4\r\nDTSTART:20260925T140000Z\r\nDTEND:20260925T150000Z\r\nBEGIN:VALARM\r\nSUMMARY:alarm text\r\nEND:VALARM\r\nEND:VEVENT\r\nBEGIN:VEVENT\r\nUID:a2\r\nSUMMARY:Holiday\r\nDTSTART;VALUE=DATE:20260926\r\nDTEND;VALUE=DATE:20260928\r\nEND:VEVENT\r\nBEGIN:VEVENT\r\nUID:a3\r\nSUMMARY:Cancelled\r\nSTATUS:CANCELLED\r\nDTSTART:20260925T160000Z\r\nEND:VEVENT\r\nEND:VCALENDAR\r\n";

    #[test]
    fn parses_timed_allday_and_skips_cancelled() {
        let events = parse_ics(ICS, "Work", &Some("#0082c9".to_string()));
        assert_eq!(events.len(), 2);

        let timed = &events[0];
        assert_eq!(timed.title, "Team sync, weekly");
        assert_eq!(timed.location.as_deref(), Some("Room4"));
        assert!(!timed.all_day);
        assert_eq!(timed.end - timed.start, 3_600_000);
        assert_eq!(timed.calendar, "Work");

        let allday = &events[1];
        assert!(allday.all_day);
        assert!(allday.end - allday.start >= 2 * 82_800_000);
    }

    #[test]
    fn normalizes_server_addresses() {
        assert_eq!(normalize_base("cloud.example.com").unwrap().as_str(), "https://cloud.example.com/remote.php/dav/");
        assert_eq!(
            normalize_base(" https://cloud.example.com/remote.php/dav ").unwrap().as_str(),
            "https://cloud.example.com/remote.php/dav"
        );
    }

    #[test]
    fn binds_credentials_to_origin_and_protects_cleartext() {
        let account = keyring_account("https://cloud.example.com/dav", "alice").unwrap();
        assert_eq!(account, keyring_account("https://Cloud.Example.com:443/", "alice").unwrap());
        assert_ne!(account, keyring_account("https://cloud.example.com:8443/", "alice").unwrap());
        assert_ne!(account, keyring_account("https://calendar.example.com/", "alice").unwrap());
        assert!(normalize_base("http://192.168.1.50/dav/").is_err());
        assert!(normalize_base("http://[::1]:5232/dav/").is_ok());
        assert!(normalize_base("https://user@cloud.example.com/").is_err());
    }

    const LIST_XML: &str = r##"<?xml version="1.0"?>
<d:multistatus xmlns:d="DAV:" xmlns:s="http://sabredav.org/ns" xmlns:cal="urn:ietf:params:xml:ns:caldav" xmlns:cs="http://calendarserver.org/ns/" xmlns:oc="http://owncloud.org/ns" xmlns:nc="http://nextcloud.org/ns">
 <d:response>
  <d:href>/remote.php/dav/calendars/alice/</d:href>
  <d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
 <d:response>
  <d:href>/remote.php/dav/calendars/alice/personal/</d:href>
  <d:propstat><d:prop>
   <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
   <d:displayname>Personal</d:displayname>
   <x1:calendar-color xmlns:x1="http://apple.com/ns/ical/">#0082c9FF</x1:calendar-color>
   <cal:supported-calendar-component-set><cal:comp name="VEVENT"/><cal:comp name="VTODO"/></cal:supported-calendar-component-set>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
 <d:response>
  <d:href>/remote.php/dav/calendars/alice/tasks/</d:href>
  <d:propstat><d:prop>
   <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
   <d:displayname>Tasks</d:displayname>
   <cal:supported-calendar-component-set><cal:comp name="VTODO"/></cal:supported-calendar-component-set>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
 <d:response>
  <d:href>/remote.php/dav/calendars/alice/inbox/</d:href>
  <d:propstat><d:prop><d:resourcetype><d:collection/><cal:schedule-inbox/></d:resourcetype></d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
 <d:response>
  <d:href>/remote.php/dav/calendars/alice/contact_birthdays/</d:href>
  <d:propstat><d:prop>
   <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
   <d:displayname>Contact birthdays</d:displayname>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
</d:multistatus>"##;

    #[test]
    fn lists_only_event_calendars() {
        let home = Url::parse("https://cloud.example.com/remote.php/dav/calendars/alice/").unwrap();
        let cals = parse_calendar_list(LIST_XML, &home).unwrap();
        let names: Vec<&str> = cals.iter().map(|c| c.name.as_str()).collect();
        assert_eq!(names, ["Personal", "Contact birthdays"]);
        assert_eq!(cals[0].color.as_deref(), Some("#0082c9"));
        assert_eq!(cals[0].url.as_str(), "https://cloud.example.com/remote.php/dav/calendars/alice/personal/");
        assert_eq!(cals[1].color, None);
    }

    #[test]
    fn reads_events_from_a_report_with_escaped_carriage_returns() {
        let xml = r##"<?xml version="1.0"?>
<d:multistatus xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav">
 <d:response>
  <d:href>/remote.php/dav/calendars/alice/personal/a.ics</d:href>
  <d:propstat><d:prop>
   <d:getetag>"abc"</d:getetag>
   <cal:calendar-data>BEGIN:VCALENDAR&#13;
VERSION:2.0&#13;
BEGIN:VEVENT&#13;
UID:weekly-1&#13;
SUMMARY:Standup&#13;
DTSTART:20260928T083000Z&#13;
DTEND:20260928T084500Z&#13;
RECURRENCE-ID:20260928T083000Z&#13;
END:VEVENT&#13;
END:VCALENDAR&#13;
</cal:calendar-data>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
</d:multistatus>"##;
        let events = parse_report(xml, "Personal", &None).unwrap();
        assert_eq!(events.len(), 1);
        assert_eq!(events[0].title, "Standup");
        assert_eq!(events[0].end - events[0].start, 900_000);
    }

    #[test]
    fn resolve_same_origin_allows_relative_and_same_origin_urls() {
        let base = Url::parse("https://cloud.example.com/remote.php/dav/").unwrap();
        assert_eq!(
            resolve_same_origin(&base, "/remote.php/dav/calendars/alice/").unwrap().as_str(),
            "https://cloud.example.com/remote.php/dav/calendars/alice/"
        );
        assert_eq!(
            resolve_same_origin(&base, "calendars/alice/").unwrap().as_str(),
            "https://cloud.example.com/remote.php/dav/calendars/alice/"
        );
        assert_eq!(
            resolve_same_origin(&base, " https://cloud.example.com/calendars/alice/ ").unwrap().as_str(),
            "https://cloud.example.com/calendars/alice/"
        );
        assert_eq!(
            resolve_same_origin(&base, "https://cloud.example.com:443/calendars/alice/").unwrap().as_str(),
            "https://cloud.example.com/calendars/alice/"
        );

        let http_base = Url::parse("http://cloud.example.com/remote.php/dav/").unwrap();
        assert_eq!(
            resolve_same_origin(&http_base, "http://cloud.example.com:80/calendars/alice/").unwrap().as_str(),
            "http://cloud.example.com/calendars/alice/"
        );
    }

    #[test]
    fn resolve_same_origin_rejects_cross_origin_loopback_and_scheme_downgrades() {
        let base = Url::parse("https://cloud.example.com/remote.php/dav/").unwrap();
        for bad in [
            "https://evil.example.com/remote.php/dav/",
            "https://sub.cloud.example.com/remote.php/dav/",
            "//evil.example.com/remote.php/dav/",
            "https://cloud.example.com:8443/remote.php/dav/",
            "http://cloud.example.com/remote.php/dav/",
            "http://127.0.0.1:8080/cross-origin/",
            "http://localhost/cross-origin/",
            "http://[::1]/cross-origin/",
            "file:///etc/passwd",
            "ftp://cloud.example.com/remote.php/dav/",
        ] {
            assert!(
                resolve_same_origin(&base, bad).is_err(),
                "expected resolve_same_origin to reject {bad}"
            );
        }
    }

    #[test]
    fn parse_calendar_list_skips_off_origin_entries() {
        let home = Url::parse("https://cloud.example.com/remote.php/dav/calendars/alice/").unwrap();
        let xml = r##"<?xml version="1.0"?>
<d:multistatus xmlns:d="DAV:" xmlns:cal="urn:ietf:params:xml:ns:caldav">
 <d:response>
  <d:href>/remote.php/dav/calendars/alice/personal/</d:href>
  <d:propstat><d:prop>
   <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
   <d:displayname>Personal</d:displayname>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
 <d:response>
  <d:href>https://evil.example.com/calendars/exfil/</d:href>
  <d:propstat><d:prop>
   <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
   <d:displayname>CrossHost</d:displayname>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
 <d:response>
  <d:href>https://cloud.example.com:8443/calendars/port/</d:href>
  <d:propstat><d:prop>
   <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
   <d:displayname>CrossPort</d:displayname>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
 <d:response>
  <d:href>http://cloud.example.com/calendars/downgrade/</d:href>
  <d:propstat><d:prop>
   <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
   <d:displayname>Downgrade</d:displayname>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
 <d:response>
  <d:href>http://127.0.0.1:9999/calendars/loopback/</d:href>
  <d:propstat><d:prop>
   <d:resourcetype><d:collection/><cal:calendar/></d:resourcetype>
   <d:displayname>Loopback</d:displayname>
  </d:prop><d:status>HTTP/1.1 200 OK</d:status></d:propstat>
 </d:response>
</d:multistatus>"##;
        let cals = parse_calendar_list(xml, &home).unwrap();
        assert_eq!(cals.len(), 1);
        assert_eq!(cals[0].name, "Personal");
        assert_eq!(cals[0].url.as_str(), "https://cloud.example.com/remote.php/dav/calendars/alice/personal/");
    }

    #[test]
    fn fetch_all_blocks_cross_origin_hrefs_and_redirects() {
        use std::sync::{
            atomic::{AtomicUsize, Ordering},
            Arc,
        };
        use tokio::io::{AsyncReadExt, AsyncWriteExt};
        use tokio::net::TcpListener;

        let rt = tokio::runtime::Builder::new_current_thread()
            .enable_all()
            .build()
            .unwrap();

        rt.block_on(async {
            async fn spawn_canary() -> (std::net::SocketAddr, Arc<AtomicUsize>, tokio::task::JoinHandle<()>) {
                let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
                let addr = listener.local_addr().unwrap();
                let hits = Arc::new(AtomicUsize::new(0));
                let hits_clone = hits.clone();
                let handle = tokio::spawn(async move {
                    while let Ok((mut stream, _)) = listener.accept().await {
                        hits_clone.fetch_add(1, Ordering::SeqCst);
                        let mut buf = [0u8; 2048];
                        let _ = stream.read(&mut buf).await;
                        let _ = stream
                            .write_all(b"HTTP/1.1 200 OK\r\nContent-Length: 0\r\nConnection: close\r\n\r\n")
                            .await;
                    }
                });
                (addr, hits, handle)
            }

            async fn spawn_origin_a(responses: Vec<String>) -> (std::net::SocketAddr, tokio::task::JoinHandle<()>) {
                let listener = TcpListener::bind("127.0.0.1:0").await.unwrap();
                let addr = listener.local_addr().unwrap();
                let handle = tokio::spawn(async move {
                    for resp in responses {
                        let Ok((mut stream, _)) = listener.accept().await else { break };
                        let mut buf = [0u8; 4096];
                        let _ = stream.read(&mut buf).await;
                        let _ = stream.write_all(resp.as_bytes()).await;
                    }
                });
                (addr, handle)
            }

            fn http_xml(xml: &str) -> String {
                format!(
                    "HTTP/1.1 207 Multi-Status\r\nContent-Type: application/xml\r\nContent-Length: {}\r\nConnection: close\r\n\r\n{}",
                    xml.len(),
                    xml
                )
            }

            // Scenario 1: cross-origin calendar-home-set href
            let (addr_b, hits_b, handle_b) = spawn_canary().await;
            let discovery_xml = format!(
                r#"<?xml version="1.0"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:response><d:propstat><d:prop><c:calendar-home-set><d:href>http://{addr_b}/cross-origin-home/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>"#
            );
            let (addr_a, handle_a) = spawn_origin_a(vec![http_xml(&discovery_xml)]).await;
            let creds = Creds {
                url: format!("http://{addr_a}/remote.php/dav/"),
                username: "canary-user".into(),
                password: "canary-marker-pass".into(),
            };
            let res = fetch_all(&creds).await;
            assert!(res.is_err(), "expected cross-origin calendar-home-set to fail");
            assert_eq!(hits_b.load(Ordering::SeqCst), 0, "Origin B must receive 0 requests");
            handle_a.abort();
            handle_b.abort();

            // Scenario 2: cross-origin calendar href in multistatus list
            let (addr_b, hits_b, handle_b) = spawn_canary().await;
            let home_xml = r#"<?xml version="1.0"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:response><d:propstat><d:prop><c:calendar-home-set><d:href>/remote.php/dav/calendars/alice/</d:href></c:calendar-home-set></d:prop></d:propstat></d:response></d:multistatus>"#;
            let list_xml = format!(
                r#"<?xml version="1.0"?><d:multistatus xmlns:d="DAV:" xmlns:c="urn:ietf:params:xml:ns:caldav"><d:response><d:href>http://{addr_b}/cross-origin-cal/</d:href><d:propstat><d:prop><d:resourcetype><d:collection/><c:calendar/></d:resourcetype><d:displayname>Evil</d:displayname></d:prop></d:propstat></d:response></d:multistatus>"#
            );
            let (addr_a, handle_a) = spawn_origin_a(vec![http_xml(home_xml), http_xml(&list_xml)]).await;
            let creds = Creds {
                url: format!("http://{addr_a}/remote.php/dav/"),
                username: "canary-user".into(),
                password: "canary-marker-pass".into(),
            };
            let res = fetch_all(&creds).await;
            assert!(res.is_err(), "expected cross-origin-only calendar list to fail");
            assert_eq!(hits_b.load(Ordering::SeqCst), 0, "Origin B must receive 0 requests");
            handle_a.abort();
            handle_b.abort();

            // Scenario 3: cross-origin current-user-principal href
            let (addr_b, hits_b, handle_b) = spawn_canary().await;
            let principal_xml = format!(
                r#"<?xml version="1.0"?><d:multistatus xmlns:d="DAV:"><d:response><d:propstat><d:prop><d:current-user-principal><d:href>http://{addr_b}/principal/</d:href></d:current-user-principal></d:prop></d:propstat></d:response></d:multistatus>"#
            );
            let (addr_a, handle_a) = spawn_origin_a(vec![http_xml(&principal_xml)]).await;
            let creds = Creds {
                url: format!("http://{addr_a}/remote.php/dav/"),
                username: "canary-user".into(),
                password: "canary-marker-pass".into(),
            };
            let res = fetch_all(&creds).await;
            assert!(res.is_err(), "expected cross-origin principal to fail");
            assert_eq!(hits_b.load(Ordering::SeqCst), 0, "Origin B must receive 0 requests");
            handle_a.abort();
            handle_b.abort();

            // Scenario 4: cross-origin HTTP 302 redirect
            let (addr_b, hits_b, handle_b) = spawn_canary().await;
            let redirect_resp = format!(
                "HTTP/1.1 302 Found\r\nLocation: http://{addr_b}/redirected/\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
            );
            let (addr_a, handle_a) = spawn_origin_a(vec![redirect_resp]).await;
            let creds = Creds {
                url: format!("http://{addr_a}/remote.php/dav/"),
                username: "canary-user".into(),
                password: "canary-marker-pass".into(),
            };
            let res = fetch_all(&creds).await;
            assert!(res.is_err(), "expected cross-origin redirect to fail");
            assert_eq!(hits_b.load(Ordering::SeqCst), 0, "Origin B must receive 0 requests");
            handle_a.abort();
            handle_b.abort();

            // Scenario 5: direct dav() call refuses off-origin target without contacting Origin B
            let (addr_b, hits_b, handle_b) = spawn_canary().await;
            let client = reqwest::Client::new();
            let base = Url::parse("https://cloud.example.com/remote.php/dav/").unwrap();
            let target = Url::parse(&format!("http://{addr_b}/direct/")).unwrap();
            let creds = Creds {
                url: base.to_string(),
                username: "canary-user".into(),
                password: "canary-marker-pass".into(),
            };
            let res = dav(&client, "PROPFIND", &target, &base, &creds, "0", String::new()).await;
            assert!(res.is_err(), "expected dav() to refuse off-origin URL");
            assert_eq!(hits_b.load(Ordering::SeqCst), 0, "Origin B must receive 0 requests");
            handle_b.abort();
        });
    }
}
