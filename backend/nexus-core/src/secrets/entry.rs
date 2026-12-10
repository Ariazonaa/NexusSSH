//! Was in einem Eintrag des Schlüsselbunds steht: eine Kennung, das Ziel, für das gespeichert wurde, und das Geheimnis.
//!
//! Ein Eintrag je Geheimnis und alles in einem Wert: So kann kein Teil fehlen, zu einem anderen gehören oder später kommen.

use rand::TryRng;
use zeroize::Zeroizing;

use super::SecretId;

/// Die Fassung des Formats. Danach je eine Zeile: Kennung, Ziel; der Rest ist das Geheimnis.
const HEADER: &str = "nexusssh-secret 1\n";

#[derive(Debug, PartialEq, Eq)]
pub(super) struct Entry<'a> {
    pub id: SecretId,
    pub target: &'a str,
    pub secret: &'a str,
}

/// Eine Kennung, die es noch nicht gibt: 128 Bit vom Betriebssystem.
pub(super) fn new_id() -> Option<SecretId> {
    let mut bytes = [0; 16];
    rand::rngs::SysRng.try_fill_bytes(&mut bytes).ok()?;
    Some(SecretId::from_be_bytes(bytes))
}

pub(super) fn id_text(id: SecretId) -> String {
    format!("{id:032x}")
}

/// Genau so, wie [`id_text`] sie schreibt.
pub(super) fn parse_id(text: &str) -> Option<SecretId> {
    let id = SecretId::from_str_radix(text, 16).ok()?;
    (id_text(id) == text).then_some(id)
}

/// `None`: Ein Ziel mit Zeilenumbruch ließe sich nicht zurücklesen.
pub(super) fn build(entry: &Entry<'_>) -> Option<Zeroizing<String>> {
    if entry.target.contains('\n') {
        return None;
    }

    let id = id_text(entry.id);
    let parts = [HEADER, &id, "\n", entry.target, "\n", entry.secret];
    // Auf einmal in der ganzen Länge: Beim Wachsen blieben Stücke des Geheimnisses im Speicher.
    let mut text = Zeroizing::new(String::with_capacity(parts.iter().map(|part| part.len()).sum()));
    for part in parts {
        text.push_str(part);
    }

    Some(text)
}

/// `None`: Das hat diese Fassung der App nicht geschrieben – hier ist nichts Brauchbares.
pub(super) fn parse(value: &[u8]) -> Option<Entry<'_>> {
    let mut lines = std::str::from_utf8(value).ok()?.strip_prefix(HEADER)?.splitn(3, '\n');
    Some(Entry {
        id: parse_id(lines.next()?)?,
        target: lines.next()?,
        secret: lines.next()?,
    })
}

/// Für die Zufallstests: Was sich lesen lässt, ist genau das, was dafür geschrieben würde.
pub(super) fn exercise(data: &[u8]) {
    if let Some(entry) = parse(data) {
        let built = build(&entry);
        assert_eq!(built.as_ref().map(|text| text.as_bytes()), Some(data));
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const ID: &str = "000000000000000000000000000000ab";

    #[test]
    fn it_comes_back_as_it_was_written() {
        for (target, secret) in [
            ("ssh|deploy@web.example:22", "geheim"),
            ("", ""),
            ("", "zwei\nZeilen\n"),
            ("t", "nexusssh-secret 1\n"),
        ] {
            let entry = Entry {
                id: 0xAB,
                target,
                secret,
            };
            let built = build(&entry).unwrap();
            assert_eq!(built.as_str(), format!("nexusssh-secret 1\n{ID}\n{target}\n{secret}"));
            assert_eq!(parse(built.as_bytes()), Some(entry));
        }
    }

    #[test]
    fn a_target_cannot_pretend_to_be_more_than_one_line() {
        let entry = Entry {
            id: 1,
            target: "ssh|a@b:22\n",
            secret: "s",
        };
        assert_eq!(build(&entry), None);
    }

    #[test]
    fn anything_else_is_nothing_usable() {
        for text in [
            String::new(),
            "geheim".to_owned(),
            "ssh|deploy@web.example:22".to_owned(),
            format!("nexusssh-secret 2\n{ID}\nt\ns"),
            format!(" nexusssh-secret 1\n{ID}\nt\ns"),
            format!("nexusssh-secret 1\r\n{ID}\r\nt\r\ns"),
            format!("nexusssh-secret 1\n{ID}"),
            format!("nexusssh-secret 1\n{ID}\nt"),
            format!("nexusssh-secret 1\n{}\nt\ns", ID.to_uppercase()),
            format!("nexusssh-secret 1\n+{}\nt\ns", &ID[1..]),
            format!("nexusssh-secret 1\n{}\nt\ns", &ID[1..]),
            format!("nexusssh-secret 1\n0{ID}\nt\ns"),
        ] {
            assert_eq!(parse(text.as_bytes()), None, "{text}");
        }

        assert_eq!(parse(&[0xFF; 40]), None);
        assert_eq!(parse(&[HEADER.as_bytes(), ID.as_bytes(), b"\nt\n\xff"].concat()), None);
    }

    #[test]
    fn every_id_is_another_one() {
        let ids: std::collections::HashSet<_> = (0..100).map(|_| new_id().unwrap()).collect();
        assert_eq!(ids.len(), 100);
    }
}
