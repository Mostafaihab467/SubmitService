//! Plain SMTP to the anonymous relay (no login, no TLS), like the .NET app.
use std::io::{BufRead, BufReader, Write};
use std::net::{TcpStream, ToSocketAddrs};
use std::time::Duration;

pub fn recipients(list: &str) -> Vec<String> {
    list.split([',', ';']).map(str::trim).filter(|s| !s.is_empty()).map(str::to_string).collect()
}

pub fn valid_address(text: &str) -> bool {
    let t = text.trim();
    matches!(t.split_once('@'), Some((user, host)) if !user.is_empty() && !host.is_empty() && !host.contains('@'))
        && !t.contains([' ', '<', '>', '\r', '\n', ',', ';'])
}

pub fn send(server: &str, port: u16, sender: &str, to: &str, subject: &str, body: &str) -> Result<(), String> {
    let to = recipients(to);
    if to.is_empty() || server.trim().is_empty() || !valid_address(sender) || !to.iter().all(|a| valid_address(a)) {
        return Err("SMTP server, sender or recipients are not configured correctly.".into());
    }
    let timeout = Duration::from_secs(30);
    let address = (server.trim(), port).to_socket_addrs().map_err(|e| e.to_string())?.next().ok_or("unknown SMTP server")?;
    let stream = TcpStream::connect_timeout(&address, timeout).map_err(|e| e.to_string())?;
    stream.set_read_timeout(Some(timeout)).map_err(|e| e.to_string())?;
    stream.set_write_timeout(Some(timeout)).map_err(|e| e.to_string())?;
    let mut reader = BufReader::new(stream.try_clone().map_err(|e| e.to_string())?);
    let mut out = stream;
    let mut expect = |out: &mut TcpStream, command: &str, code: char| -> Result<(), String> {
        if !command.is_empty() {
            write!(out, "{command}\r\n").map_err(|e| e.to_string())?;
        }
        loop {
            let mut line = String::new();
            if reader.read_line(&mut line).map_err(|e| e.to_string())? == 0 {
                return Err("the SMTP server closed the connection".into());
            }
            if line.as_bytes().get(3) != Some(&b'-') {
                return if line.starts_with(code) { Ok(()) } else { Err(line.trim().to_string()) };
            }
        }
    };
    let host = std::env::var("COMPUTERNAME").unwrap_or_else(|_| "localhost".into());
    expect(&mut out, "", '2')?;
    expect(&mut out, &format!("EHLO {host}"), '2')?;
    expect(&mut out, &format!("MAIL FROM:<{}>", sender.trim()), '2')?;
    for a in &to {
        expect(&mut out, &format!("RCPT TO:<{a}>"), '2')?;
    }
    expect(&mut out, "DATA", '3')?;
    let subject: String = subject.chars().filter(|c| !c.is_control()).collect();
    let text: String = body.lines().map(|l| if l.starts_with('.') { format!(".{l}\r\n") } else { format!("{l}\r\n") }).collect();
    let message = format!(
        "From: {}\r\nTo: {}\r\nSubject: {subject}\r\nDate: {}\r\nMIME-Version: 1.0\r\nContent-Type: text/plain; charset=utf-8\r\n\r\n{text}.",
        sender.trim(),
        to.join(", "),
        chrono::Local::now().to_rfc2822()
    );
    expect(&mut out, &message, '2')?;
    let _ = write!(out, "QUIT\r\n");
    Ok(())
}
