# Email templates

A template keeps a subject and bodies in the service. An application sends its ID and the values. Specification [011](../specs/011-email-templates/spec.md), [ADR 0266](../adr/0266-email-templates.md). Off unless `EmailTemplates:Enabled=true`.

Built: the language, the admin REST API and sending. Not built yet: portal screens, preview, test send, the unsubscribe link, locales and Azure installation settings.

## Turn it on

1. Upgrade the database and grant the roles ([database runtime](database-runtime.md#schema-57-and-58-email-templates-adr-0266)).
2. Set `EmailTemplates__Enabled=true` on the hosts that serve administration and on those that serve the public API, and copy the updated `admin-nginx.conf`.

Startup fails when the setting and the grants disagree.

## Language

| Syntax | Meaning |
| --- | --- |
| `{{name}}`, `{{customer.name}}` | Insert a value, escaped for its position. |
| `{{#if path}} … {{else}} … {{/if}}` | Include when the value is truthy: not `false`, `null`, missing, `""` or `[]`. |
| `{{#each path}} … {{/each}}` | Repeat for each list item; inside, `{{this}}`, `{{this.price}}` or `{{price}}`. |
| `{{@root.currency}}` | A root value from inside `each`. |
| `{{! note }}` | Comment, removed. |
| `\{{` | A literal `{{`. |

Output accepts strings and integers. Format money, dates and decimals before sending them. A value that is used and missing refuses the request; write optional content with `{{#if}}`.

Where a placeholder may stand in HTML:

- element text and **quoted** attribute values;
- not in tag or attribute names, unquoted values, comments, `script`, `style`, `meta`, `base`, `link`, `object`, `embed`, `on…`, `style`, `srcdoc` or `srcset`;
- in `href`, `src` and other URL attributes, either at the start (`href="{{url}}"`, the value must be an absolute `https`, `http` or `mailto` URL) or after a literal `https://`, `http://` or `mailto:` (values are percent-encoded). No blocks inside the URL.

Subject values may not contain control characters, line separators or bidirectional overrides. A draft that breaks a rule is not saved; the answer names the part, line, column and reason (`invalid_template`). Markup that browsers and mail clients may read differently, and `svg` or `math` in a template with placeholders, is refused.

HTML without a text part gets one derived when it is published. Read it (`GET …/versions/{n}`) and write your own if it does not read well.

## Manage templates

Under `/api/admin/email/templates`, as a signed-in tenant administrator; every POST needs the CSRF token ([admin API](admin-api.md)).

| Request | Body |
| --- | --- |
| `GET ?after&limit`, `GET /{id}`, `GET /{id}/versions/{n}` | |
| `POST` | `{"name":"Order shipped"}` |
| `POST /{id}/draft` | `expectedRevision` (the template's, `0` when new), optionally `fromVersion` |
| `POST /{id}/draft/save` | `expectedRevision` (the draft's), `subject`, `htmlBody`, `textBody`, optional `sampleVariables` |
| `POST /{id}/draft/publish`, `/draft/delete` | `expectedRevision` (the draft's) |
| `POST /{id}/versions/{n}/activate`, `/retire` | `expectedRevision` (the template's) |
| `POST /{id}/usage` | `expectedRevision`, `allSenders`, `senderIds`, `allKeys`, `keyIds` |
| `POST /{id}/archive` | `expectedRevision` |

Publishing makes the new version current and returns warnings such as `generated_text`. The current version cannot be retired. An archived template cannot be changed or used; its name becomes free.

## Send

```http
POST /api/email/messages
Authorization: Bearer <API key>
Idempotency-Key: order-4711-shipped
Content-Type: application/json

{
  "senderId": "8c6f…", "from": "orders@example.com", "recipients": ["ada@example.org"],
  "templateId": "4b1e…",
  "variables": { "name": "Ada", "order": 4711, "trackingUrl": "https://example.com/t/4711",
                 "items": [ { "title": "Tea" } ] }
}
```

`202` returns `messageId`, `duplicate` and `templateVersion`. `templateVersion` may be sent to pin a published version; without it the current one is used. `cc`, `bcc` and `replyTo` work as for inline mail; `subject`, `textBody` and `htmlBody` must be absent or null.

| Status and `code` | Meaning |
| --- | --- |
| 400 without code | Malformed, or template and inline members mixed. |
| 400 `invalid_template_variables` | The values break a shape or size bound. |
| 400 `missing_template_variable`, `invalid_template_variable` | `variable` names it; values are never returned. |
| 400 `invalid_rendered_subject`, `template_rendered_too_large`, `template_rendered_empty` | The result is not a valid message. |
| 403 `template_unavailable` | Unknown, archived, unpublished, retired or not permitted template or version, or templates disabled. |

Other answers are those of [inline sending](public-email-api.md). Repeating a key with the same request returns the first message and version, whatever happened to the template since. Changing values, recipients or `templateVersion` under one key is `idempotency_conflict`. All recipients of one request receive the same content.

## Limits

| Item | Limit |
| --- | --- |
| Templates per organization; versions per template | 100 not archived (1,000 in all); 100 |
| Source: subject, HTML, text | 500, 49,152, 32,768 bytes |
| Nodes per part; block nesting; loop iterations per part | 2,000; 4; 1,000 |
| Variables: nesting, values, members per object or array | 4, 500, 100 |
| Variables: one string; all names and strings | 8 KiB; 32 KiB |
| Sample values stored with a version | 16 KiB |
| Senders, API keys in a restriction | 100, 100 |
| Rendered subject; rendered HTML and text | 200 bytes; 32 KiB each |

## What is kept

Template source and sample values are stored tenant data: use synthetic samples. Variables are neither stored nor logged; the rendered message follows message retention. Changes are audited without names, content or values.
