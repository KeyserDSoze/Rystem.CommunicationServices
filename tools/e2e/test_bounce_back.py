"""The report the local stack returns, and how it finds where to send it."""
import email
import unittest

import bounce_back

WIRE = ("Return-Path: <b+0123456789abcdef0123456789abcdef@bounce.sender.test>\r\n"
        "From: hello@sender.test\r\nTo: <Gone@receiver.test>\r\nSubject: Test\r\n\r\nBody\r\n")
RECORDS = {"MX bounce.sender.test": ["20 spare.platform.test", "10 mx.platform.test"],
           "A mx.platform.test": ["10.213.0.16"]}


class Report(unittest.TestCase):
    def test_it_goes_to_the_return_path_and_says_which_recipient_does_not_exist(self):
        to, text = bounce_back.report(WIRE)
        self.assertEqual("b+0123456789abcdef0123456789abcdef@bounce.sender.test", to)
        self.assertNotIn("\n", text.replace("\r\n", ""))
        message = email.message_from_string(text)
        self.assertEqual("multipart/report", message.get_content_type())
        self.assertEqual("delivery-status", message.get_param("report-type"))
        status = message.get_payload(1)
        self.assertEqual("message/delivery-status", status.get_content_type())
        fields = status.get_payload(1)
        self.assertEqual(("rfc822; Gone@receiver.test", "failed", "5.1.1"),
                         (fields["Final-Recipient"], fields["Action"], fields["Status"]))

    def test_the_server_is_the_best_published_mail_exchanger(self):
        self.assertEqual(("mx.platform.test", "10.213.0.16"), bounce_back.mail_server(RECORDS, "Bounce.Sender.Test"))

    def test_a_message_without_a_return_path_or_an_unpublished_domain_is_an_error(self):
        with self.assertRaises(ValueError):
            bounce_back.report("To: a@receiver.test\r\n\r\nx")
        with self.assertRaises(ValueError):
            bounce_back.mail_server(RECORDS, "other.test")


if __name__ == "__main__":
    unittest.main()
