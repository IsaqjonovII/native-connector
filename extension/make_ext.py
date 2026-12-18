"""Writes the XML dump of the AIBA connector extension into OUT, ready for /LoadConfigFromFiles.
usage: make_ext.py OUT [VERSION]

Nothing is adopted from the customer's configuration and there are no own tables: installing it never restructures
the database, and one build runs on 8.3.14 and newer. UUIDs are derived from names, so builds are stable."""
import pathlib, shutil, sys, uuid

out, version = pathlib.Path(sys.argv[1]), sys.argv[2] if len(sys.argv) > 2 else "0.1.0"
src = pathlib.Path(__file__).parent / "src"
if out.exists():
    shutil.rmtree(out)
NS = uuid.UUID("5b0c4f5e-6f0b-4d53-9a5e-a1ba00000001")
uid = lambda name: str(uuid.uuid5(NS, name))
HEAD = ('<?xml version="1.0" encoding="UTF-8"?>\n<MetaDataObject xmlns="http://v8.1c.ru/8.3/MDClasses" '
        'xmlns:app="http://v8.1c.ru/8.2/managed-application/core" xmlns:v8="http://v8.1c.ru/8.1/data/core" '
        'xmlns:xr="http://v8.1c.ru/8.3/xcf/readable" xmlns:xs="http://www.w3.org/2001/XMLSchema" '
        'xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance" version="2.9">')


def put(path, body):
    p = out / path
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_text(HEAD + body + "</MetaDataObject>\n", "utf-8-sig")


def synonym(text):
    return f"<Synonym><v8:item><v8:lang>ru</v8:lang><v8:content>{text}</v8:content></v8:item></Synonym>"


def module(name, **flags):
    f = lambda k: str(flags.get(k, False)).lower()
    put(f"CommonModules/{name}.xml",
        f'<CommonModule uuid="{uid(name)}"><Properties><Name>{name}</Name>{synonym("AIBA connector")}<Comment/><Global>false</Global>'
        f'<ClientManagedApplication>false</ClientManagedApplication><Server>{f("server")}</Server>'
        f'<ExternalConnection>{f("external")}</ExternalConnection><ClientOrdinaryApplication>false</ClientOrdinaryApplication>'
        f'<ServerCall>{f("call")}</ServerCall><Privileged>false</Privileged>'
        f'<ReturnValuesReuse>{"DuringSession" if flags.get("cached") else "DontUse"}</ReturnValuesReuse></Properties></CommonModule>')
    code(name, f"CommonModules/{name}")
    return f"<CommonModule>{name}</CommonModule>"


def code(name, folder):
    p = out / folder / "Ext" / "Module.bsl"
    p.parent.mkdir(parents=True, exist_ok=True)
    p.write_text((src / f"{name}.bsl").read_text("utf-8"), "utf-8-sig")


def http(name, root, templates):
    body = "".join(
        f'<URLTemplate uuid="{uid(name + t)}"><Properties><Name>{t}</Name>{synonym(t)}<Comment/><Template>{url}</Template></Properties><ChildObjects>'
        f'<Method uuid="{uid(name + t + "m")}"><Properties><Name>POST</Name>{synonym("POST")}<Comment/><HTTPMethod>POST</HTTPMethod>'
        f'<Handler>{handler}</Handler></Properties></Method></ChildObjects></URLTemplate>' for t, url, handler in templates)
    put(f"HTTPServices/{name}.xml",
        f'<HTTPService uuid="{uid(name)}"><Properties><Name>{name}</Name>{synonym("AIBA connector")}<Comment/><RootURL>{root}</RootURL>'
        f'<ReuseSessions>AutoUse</ReuseSessions><SessionMaxAge>600</SessionMaxAge></Properties><ChildObjects>{body}</ChildObjects></HTTPService>')
    code(name, f"HTTPServices/{name}")
    return f"<HTTPService>{name}</HTTPService>"


children = (module("AIBA_LogFiles", server=True, call=True) + module("AIBA_LogFolder", server=True, cached=True) +
            # Also "Server": 1C does not show an extension's module over COM when it is external-connection only.
            module("AIBA_LogGate", external=True, server=True))
if (src / "AIBA_Http.bsl").exists():
    children += module("AIBA_Query", server=True) if (src / "AIBA_Query.bsl").exists() else ""
    children += http("AIBA_Http", "aiba-connector", [("Logs", "/logs/{op}", "Журнал"), ("Query", "/query", "Запросы")])

classes = ["9cd510cd-abfc-11d4-9434-004095e12fc7", "9fcd25a0-4822-11d4-9414-008048da11f9", "e3687481-0a87-462c-a166-9f34594f9bba",
           "9de14907-ec23-4a07-96f0-85521cb6b53b", "51f2d5d8-ea4d-4064-8892-82951750031e", "e68182ea-4237-4383-967f-90c1e3370bc7"]
internal = "".join(f"<xr:ContainedObject><xr:ClassId>{c}</xr:ClassId><xr:ObjectId>{uid(c)}</xr:ObjectId></xr:ContainedObject>" for c in classes)
put("Configuration.xml",
    f'<Configuration uuid="{uid("AIBAConnector")}"><InternalInfo>{internal}</InternalInfo><Properties><Name>AIBAConnector</Name>'
    f'{synonym("AIBA Connector")}<Comment/><ConfigurationExtensionPurpose>Customization</ConfigurationExtensionPurpose>'
    '<ObjectBelonging>Adopted</ObjectBelonging><KeepMappingToExtendedConfigurationObjectsByIDs>true</KeepMappingToExtendedConfigurationObjectsByIDs>'
    '<NamePrefix>AIBA_</NamePrefix><ConfigurationExtensionCompatibilityMode>Version8_3_14</ConfigurationExtensionCompatibilityMode>'
    '<DefaultRunMode>ManagedApplication</DefaultRunMode><UsePurposes><v8:Value xsi:type="app:ApplicationUsePurpose">PlatformApplication</v8:Value></UsePurposes>'
    f'<ScriptVariant>Russian</ScriptVariant><Vendor>AIBA</Vendor><Version>{version}</Version><DefaultLanguage>Language.Русский</DefaultLanguage>'
    '<BriefInformation/><DetailedInformation/><Copyright/><VendorInformationAddress/><ConfigurationInformationAddress/>'
    f'<InterfaceCompatibilityMode>TaxiEnableVersion8_2</InterfaceCompatibilityMode></Properties><ChildObjects><Language>Русский</Language>{children}</ChildObjects></Configuration>')
# The adopted language needs an ID of our own: with one another extension also uses, 1C installs this one and
# silently never applies it ("Internal ID conflict").
put("Languages/Русский.xml",
    f'<Language uuid="{uid("Language.Русский")}"><InternalInfo/><Properties><Name>Русский</Name><Comment/><ObjectBelonging>Adopted</ObjectBelonging>'
    '<ExtendedConfigurationObject>db4a9ccb-9ef5-4b3c-8577-b6fe5db1b62e</ExtendedConfigurationObject><LanguageCode>ru</LanguageCode></Properties></Language>')
print("written", out, version)
