"""Static contract for literal endpoint maps and private ingress rules.

Deliberately fail on unrecognized mapping syntax instead of silently omitting
a newly introduced endpoint. Dynamic route construction needs explicit review.
"""
from pathlib import Path
import re
import unittest

ROOT=Path(__file__).resolve().parents[2]
APP=ROOT/"src/backend/Applications"
ID="00000000-0000-4000-8000-000000000001"

def routes(area="/api/admin/"):
    result=set()
    for path in sorted(APP.rglob("*Endpoints.cs")):
        groups={}
        for line in path.read_text().splitlines():
            group=re.search(r'var (\w+)\s*=\s*app\.MapGroup\("([^"]+)"\)',line)
            if group:
                groups[group[1]]=group[2]
            endpoint=re.search(r'(\w+)\.Map(Get|Post|Put|Patch|Delete)\("([^"]*)"',line)
            if endpoint:
                receiver,method,relative=endpoint.groups()
                prefix="" if receiver=="app" else groups[receiver]
                route=prefix+relative
                if route.startswith(area):
                    concrete=re.sub(r'\{\w+:int\}','1',re.sub(r'\{\w+:guid\}',ID,route))
                    if re.search(r'\{[^}]+\}',concrete):
                        raise ValueError("Unsupported administrative route parameter")
                    result.add(method.upper()+":"+concrete)
            elif path.name not in ("PublicEmailEndpoints.cs","UnsubscribeEndpoints.cs") and re.search(r'\.Map(?:Get|Post|Put|Patch|Delete)\(',line):
                raise ValueError("Nonliteral administrative endpoint needs explicit review")
    return result

def ingress_rules(name="admin-nginx.conf",variable="admin_route"):
    config=(ROOT/"deploy/nginx"/name).read_text()
    block=config.split('map "$request_method:$uri" $'+variable+' {',1)[1].split("\n    }",1)[0]
    result=[]
    for line in block.splitlines():
        if not line.strip() or line.strip()=="default denied;":
            continue
        match=re.fullmatch(r'\s*"~(\*?)(\^.+\$)"\s+(read|write|list|scoped|scopedmail|audit|messages|deliveries|callback|autoconfig);\s*',line)
        if not match:
            raise ValueError("Unsupported ingress map rule")
        result.append((re.compile(match[2],re.IGNORECASE if match[1] else 0),match[3]))
    return result

def admits(method,path,args=""):
    """What the admin edge does with a request: its route map, then its query map."""
    kinds=[kind for pattern,kind in ingress_rules() if pattern.fullmatch(method+":"+path)]
    if not kinds:
        return False
    config=(ROOT/"deploy/nginx/admin-nginx.conf").read_text()
    block=config.split('map "$admin_route:$args" $admin_query_ok {',1)[1].split("\n    }",1)[0]
    value=kinds[0]+":"+args
    for line in block.splitlines():
        rule=re.fullmatch(r'\s*"(~?)(.*)"\s+1;\s*',line)
        if rule and (re.search(rule[2],value) if rule[1] else value==rule[2]):
            return True
    return False

class AdminRouteContract(unittest.TestCase):
    # The lists of an organization's things can be narrowed to one service (014-AC-09), in one fixed place.
    def test_lists_admit_one_service_and_nothing_else_does(self):
        service="serviceId="+ID
        for path in ("email/domains","email/senders","email/sender-groups","email/api-keys","email/templates"):
            for args in ("","limit=100",service,"limit=100&"+service,"after="+ID+"&"+service,
                         "limit=50&after="+ID+"&"+service,"after="+ID+"&limit=50&"+service,"after="+ID+"&limit=50"):
                with self.subTest(path=path,args=args):
                    self.assertTrue(admits("GET","/api/admin/"+path,args))
            for args in (service+"&limit=100",service+"&"+service,"serviceId=all","serviceId=","name=x",
                         "limit=100&"+service+"&x=1"):
                with self.subTest(path=path,args=args):
                    self.assertFalse(admits("GET","/api/admin/"+path,args))
        for path in ("mail/domains","mail/mailboxes","mail/aliases"):
            for args in ("",service):
                with self.subTest(path=path,args=args):
                    self.assertTrue(admits("GET","/api/admin/"+path,args))
            for args in ("limit=100",service+"&x=1","serviceId=all","x=1&"+service):
                with self.subTest(path=path,args=args):
                    self.assertFalse(admits("GET","/api/admin/"+path,args))
        self.assertTrue(admits("GET","/api/admin/email/messages","limit=25&state=failed&"+service))
        self.assertTrue(admits("GET","/api/admin/email/messages","limit=25&sender="+ID+"&from=2026-12-01T00:00:00Z&"+service))
        self.assertFalse(admits("GET","/api/admin/email/messages","limit=25&"+service+"&state=failed"))
        self.assertTrue(admits("GET","/api/admin/organizations/current/services"))
        for path in ("organizations","organizations/current/services","organizations/current/audit",
                     "organizations/current/administrators","mail/users","mail/settings","email/readiness",
                     "marketplace/subscription"):
            with self.subTest(path=path):
                self.assertFalse(admits("GET","/api/admin/"+path,service))

    # What was sent to a webhook is read a page at a time, in the one order the portal asks in (003).
    def test_webhook_deliveries_admit_their_page_and_state_and_nothing_else(self):
        path="/api/admin/email/webhooks/"+ID+"/deliveries"
        for args in ("","limit=50","limit=50&state=failed","limit=50&state=in_progress","limit=50&before="+ID,
                     "limit=100&state=succeeded&before="+ID):
            with self.subTest(args=args):
                self.assertTrue(admits("GET",path,args))
        for args in ("limit=101","limit=0","state=failed","limit=50&state=other","limit=50&before=1",
                     "limit=50&before="+ID+"&state=failed","limit=50&url=https://example.test","before="+ID):
            with self.subTest(args=args):
                self.assertFalse(admits("GET",path,args))
        self.assertTrue(admits("GET","/api/admin/email/webhooks"))
        self.assertFalse(admits("GET","/api/admin/email/webhooks","limit=50"))
        rules=ingress_rules()
        webhooks="/api/admin/email/webhooks"
        for route in ("DELETE:"+webhooks+"/"+ID,"GET:"+webhooks+"/"+ID,"GET:"+webhooks+"/"+ID+"/test",
                      "POST:"+webhooks+"/"+ID+"/deliveries","POST:"+webhooks+"/"+ID+"/secret",
                      "POST:"+webhooks+"/"+ID+"/redeliver","POST:"+webhooks+"/not-a-guid/test"):
            with self.subTest(route=route):
                self.assertFalse(any(pattern.fullmatch(route) for pattern,_ in rules))

    # Services are never deleted, so the edge has no such route either.
    def test_services_have_no_other_route(self):
        rules=ingress_rules()
        services="/api/admin/organizations/current/services"
        for route in ("DELETE:"+services+"/"+ID,"POST:"+services+"/"+ID,"POST:"+services+"/"+ID+"/delete",
                      "GET:"+services+"/"+ID,"GET:"+services+"/"+ID+"/archive","POST:"+services+"/not-a-guid/archive"):
            with self.subTest(route=route):
                self.assertFalse(any(pattern.fullmatch(route) for pattern,_ in rules))

    def test_every_literal_admin_route_admitted(self):
        actual=routes()
        self.assertGreaterEqual(len(actual),30)
        rules=ingress_rules()
        for route in sorted(actual):
            with self.subTest(route=route):
                self.assertEqual(1,sum(bool(pattern.fullmatch(route)) for pattern,_ in rules))

    def test_denies_noncontract_methods_and_paths(self):
        rules=ingress_rules()
        for route in ("GET:/api/email/messages","GET:/api/health","GET:/api/ready",
                      "POST:/api/admin/auth/me","GET:/api/admin/organizations/current/AUDIT",
                      "GET:/api/admin/unknown","DELETE:/api/admin/email/domains/"+ID,
                      "GET:/api/admin/email/domains/"+ID+"/release",
                      "POST:/api/admin/email/domains/not-a-guid/release",
                      "POST:/api/admin/auth/mfa","GET:/api/admin/auth/mfa/confirm",
                      "POST:/api/admin/auth/mfa/disable",
                      "DELETE:/api/admin/email/templates/"+ID,"GET:/api/admin/email/templates/"+ID+"/draft",
                      "POST:/api/admin/email/templates/"+ID,"POST:/api/admin/email/templates/"+ID+"/draft/save/x",
                      "GET:/api/admin/email/templates/"+ID+"/versions/0",
                      "POST:/api/admin/email/templates/"+ID+"/versions/1000000000/activate",
                      "GET:/api/admin/email/templates/"+ID+"/preview","GET:/api/admin/email/templates/"+ID+"/test-send",
                      "POST:/api/admin/email/templates/"+ID+"/preview/x",
                      "POST:/api/admin/email/templates/"+ID+"/versions/1/test-send",
                      "GET:/api/admin/mail/mailboxes/"+ID+"/messages","DELETE:/api/admin/mail/mailboxes/"+ID,
                      "GET:/api/admin/mail/mailboxes/"+ID+"/delete","POST:/api/admin/mail/domains/"+ID+"/delete",
                      "POST:/api/admin/mail/users/"+ID+"/delete","GET:/api/admin/mail/domains/"+ID,
                      "GET:/api/admin/mail/app-passwords/"+ID+"/revoke","POST:/api/admin/mail/app-passwords/"+ID,
                      "POST:/api/admin/mail/connection","DELETE:/api/admin/mail/users/"+ID+"/app-passwords"):
            with self.subTest(route=route):
                self.assertFalse(any(pattern.fullmatch(route) for pattern,_ in rules))

    # The mail settings page of mail users is public where the portal is not (009): neither edge serves the other.
    def test_the_user_edge_admits_every_user_route_and_nothing_else(self):
        user=ingress_rules("user-nginx.conf","user_route")
        admin=ingress_rules()
        actual=routes("/api/user/")
        self.assertGreaterEqual(len(actual),9)
        for route in sorted(actual):
            with self.subTest(route=route):
                self.assertEqual(1,sum(bool(pattern.fullmatch(route)) for pattern,_ in user))
                self.assertFalse(any(pattern.fullmatch(route) for pattern,_ in admin))
        for route in sorted(routes())+["GET:/api/admin","GET:/api/admin/auth/csrf","POST:/api/admin/auth/login",
                "GET:/api/health","GET:/api/ready","POST:/api/email/messages","GET:/api/email/openapi.json",
                "GET:/api/user","GET:/api/user/unknown","DELETE:/api/user/session","GET:/api/user/oidc/start",
                "POST:/api/user/oidc/callback","POST:/api/user/app-passwords/not-a-guid/revoke",
                "GET:/index.php","GET:/.env","POST:/mail/config-v1.1.xml","GET:/autodiscover/autodiscover.xml"]:
            with self.subTest(route=route):
                self.assertFalse(any(pattern.fullmatch(route) for pattern,_ in user))
        for route in ("GET:/.well-known/autoconfig/mail/config-v1.1.xml","GET:/mail/config-v1.1.xml",
                      "POST:/autodiscover/autodiscover.xml","POST:/Autodiscover/Autodiscover.xml","GET:/api/user/oidc/callback"):
            with self.subTest(route=route):
                self.assertEqual(1,sum(bool(pattern.fullmatch(route)) for pattern,_ in user))

    def test_the_user_edge_holds_nothing_of_the_administration(self):
        config=(ROOT/"deploy/nginx/user-nginx.conf").read_text()
        proxy=(ROOT/"deploy/nginx/user-proxy.conf").read_text()
        for text in (config,proxy):
            self.assertNotIn("/api/admin",text)
            self.assertNotIn("admin-proxy.conf",text)
        for name in ("nginx.conf","admin-nginx.conf"):
            self.assertNotIn("/api/user",(ROOT/"deploy/nginx"/name).read_text())
        self.assertIn("access_log off;",config)
        self.assertIn('proxy_set_header Authorization "";',proxy)
        self.assertIn("proxy_set_header X-Forwarded-For $remote_addr;",proxy)
        self.assertIn("proxy_ssl_verify on;",proxy)

    # The billing hub's events are public, on the sending edge alone, as one POST.
    def test_the_marketplace_webhook_is_on_the_public_edge_only(self):
        source=(APP/"Marketplace/MarketplaceWebhookEndpoints.cs").read_text()
        self.assertIn('app.MapPost("/api/marketplace/webhook"',source)
        public=(ROOT/"deploy/nginx/nginx.conf").read_text()
        self.assertEqual(1,public.count("location = /api/marketplace/webhook {"))
        for name in ("admin-nginx.conf","user-nginx.conf"):
            self.assertNotIn("/api/marketplace/webhook",(ROOT/"deploy/nginx"/name).read_text())

    def test_the_callback_alone_takes_what_Microsoft_appends(self):
        rules=ingress_rules()
        for route,kind in (("GET:/api/admin/auth/entra/callback","callback"),("GET:/api/admin/auth/entra/pending","read"),
                           ("POST:/api/admin/auth/entra/start","write")):
            with self.subTest(route=route):
                self.assertEqual([kind],[found for pattern,found in rules if pattern.fullmatch(route)])
        for route in ("POST:/api/admin/auth/entra/callback","GET:/api/admin/auth/entra/start",
                      "GET:/api/admin/marketplace","GET:/api/admin/marketplace/subscriptions/"+ID):
            with self.subTest(route=route):
                self.assertFalse(any(pattern.fullmatch(route) for pattern,_ in rules))

    def test_public_proxy_does_not_reference_admin(self):
        config=(ROOT/"deploy/nginx/nginx.conf").read_text()
        self.assertNotIn("/api/admin/",config)
        self.assertNotIn("admin-proxy.conf",config)
