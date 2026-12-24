namespace Rystem.CommunicationServices.Domains.Mail.Dns;

/// <summary>SRV, CAA and TLSA are added when the features that need them are.</summary>
public enum DnsRecordType { A, Aaaa, Cname, Mx, Txt, Ns, Ptr, Srv, Caa, Tlsa }
