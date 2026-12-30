//! A JSON tree that keeps every value exactly as written. ETA's UUID is a hash of that text, so numbers and
//! string escapes must never be re-formatted.
use sha2::{Digest, Sha256};

#[derive(Debug, Clone)]
pub enum Node {
    /// Raw string, with its quotes and escapes.
    Str(String),
    /// Number, true, false or null.
    Lit(String),
    /// (raw name with quotes, value)
    Obj(Vec<(String, Node)>),
    Arr(Vec<Node>),
}

/// Decodes a raw JSON string.
pub fn unquote(raw: &str) -> String {
    serde_json::from_str(raw).unwrap_or_else(|_| raw.trim_matches('"').to_string())
}

pub fn quote(text: &str) -> String {
    serde_json::Value::from(text).to_string()
}

impl Node {
    pub fn parse(text: &str) -> Result<Node, String> {
        let mut p = Parser { text, pos: 0, depth: 0 };
        let node = p.value()?;
        p.space();
        if p.pos != text.len() {
            return Err(p.error());
        }
        Ok(node)
    }

    pub fn get(&self, name: &str) -> Option<&Node> {
        match self {
            Node::Obj(items) => items.iter().find(|(n, _)| unquote(n) == name).map(|(_, v)| v),
            _ => None,
        }
    }

    pub fn get_mut(&mut self, name: &str) -> Option<&mut Node> {
        match self {
            Node::Obj(items) => items.iter_mut().find(|(n, _)| unquote(n) == name).map(|(_, v)| v),
            _ => None,
        }
    }

    /// Replaces a property, or adds it at the end.
    pub fn set(&mut self, name: &str, value: Node) {
        if let Some(slot) = self.get_mut(name) {
            *slot = value;
        } else if let Node::Obj(items) = self {
            items.push((quote(name), value));
        }
    }

    /// Decoded string, or the literal text; "" for null, objects and arrays.
    pub fn text(&self) -> String {
        match self {
            Node::Str(raw) => unquote(raw),
            Node::Lit(raw) if raw != "null" => raw.clone(),
            _ => String::new(),
        }
    }

    pub fn compact(&self, out: &mut String) {
        match self {
            Node::Str(raw) | Node::Lit(raw) => out.push_str(raw),
            Node::Obj(items) => {
                out.push('{');
                for (i, (name, value)) in items.iter().enumerate() {
                    if i > 0 {
                        out.push(',');
                    }
                    out.push_str(name);
                    out.push(':');
                    value.compact(out);
                }
                out.push('}');
            }
            Node::Arr(items) => {
                out.push('[');
                for (i, value) in items.iter().enumerate() {
                    if i > 0 {
                        out.push(',');
                    }
                    value.compact(out);
                }
                out.push(']');
            }
        }
    }

    /// ETA's canonical text (Json.NormalizeReceipt of the toolkit).
    fn canonical(&self, array_name: &str, out: &mut String) {
        match self {
            Node::Str(raw) => out.push_str(raw),
            Node::Lit(raw) => {
                out.push('"');
                out.push_str(raw);
                out.push('"');
            }
            Node::Obj(items) => {
                for (raw_name, value) in items {
                    let name = unquote(raw_name);
                    if name.eq_ignore_ascii_case("signatures") {
                        continue;
                    }
                    let upper = name.to_uppercase();
                    out.push('"');
                    out.push_str(&upper);
                    out.push('"');
                    value.canonical(&upper, out);
                }
            }
            Node::Arr(items) => {
                for value in items {
                    out.push('"');
                    out.push_str(array_name);
                    out.push('"');
                    value.canonical("", out);
                }
            }
        }
    }

    /// SHA-256 of the canonical text. The caller sets header.uuid to "" first.
    pub fn eta_hash(&self) -> String {
        let mut text = String::new();
        self.canonical("", &mut text);
        Sha256::digest(text.as_bytes()).iter().map(|b| format!("{b:02x}")).collect()
    }
}

struct Parser<'a> {
    text: &'a str,
    pos: usize,
    depth: u32,
}

impl Parser<'_> {
    fn error(&self) -> String {
        format!("invalid JSON at position {}", self.pos)
    }

    fn peek(&self) -> Option<u8> {
        self.text.as_bytes().get(self.pos).copied()
    }

    fn space(&mut self) {
        while matches!(self.peek(), Some(b' ' | b'\t' | b'\r' | b'\n')) {
            self.pos += 1;
        }
    }

    fn string(&mut self) -> Result<String, String> {
        self.space();
        let start = self.pos;
        if self.peek() != Some(b'"') {
            return Err(self.error());
        }
        self.pos += 1;
        loop {
            match self.peek() {
                None => return Err(self.error()),
                Some(b'"') => break,
                Some(b'\\') => self.pos += 2,
                Some(_) => self.pos += 1,
            }
        }
        self.pos += 1;
        Ok(self.text[start..self.pos].to_string())
    }

    fn value(&mut self) -> Result<Node, String> {
        self.space();
        match self.peek() {
            Some(b'"') => Ok(Node::Str(self.string()?)),
            Some(open @ (b'{' | b'[')) => {
                self.depth += 1;
                if self.depth > 64 {
                    return Err(self.error());
                }
                let close = if open == b'{' { b'}' } else { b']' };
                self.pos += 1;
                let (mut fields, mut items) = (Vec::new(), Vec::new());
                loop {
                    self.space();
                    if self.peek() == Some(close) {
                        break;
                    }
                    if open == b'{' {
                        let name = self.string()?;
                        self.space();
                        if self.peek() != Some(b':') {
                            return Err(self.error());
                        }
                        self.pos += 1;
                        fields.push((name, self.value()?));
                    } else {
                        items.push(self.value()?);
                    }
                    self.space();
                    match self.peek() {
                        Some(b',') => self.pos += 1,
                        Some(c) if c == close => {}
                        _ => return Err(self.error()),
                    }
                }
                self.pos += 1;
                self.depth -= 1;
                Ok(if open == b'{' { Node::Obj(fields) } else { Node::Arr(items) })
            }
            _ => {
                let start = self.pos;
                while self.peek().is_some_and(|c| !b" \t\r\n,:{}[]\"".contains(&c)) {
                    self.pos += 1;
                }
                if start == self.pos {
                    return Err(self.error());
                }
                Ok(Node::Lit(self.text[start..self.pos].to_string()))
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn canonical_text_keeps_raw_values() {
        let receipt = Node::parse(r#"{"header":{"uuid":"","receiptNumber":"A1"},"itemData":[{"netSale":10.50}],"buyer":null}"#).unwrap();
        let mut text = String::new();
        receipt.canonical("", &mut text);
        assert_eq!(text, r#""HEADER""UUID""""RECEIPTNUMBER""A1""ITEMDATA""ITEMDATA""NETSALE""10.50""BUYER""null""#);
    }
}
